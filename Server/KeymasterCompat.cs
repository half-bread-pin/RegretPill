using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace RegretPill;

internal sealed class KeymasterPlan
{
    // IDs the snapshot Case/Vault and its keys reuse from the current profile.
    public required HashSet<MongoId> AdoptedIds { get; init; }
    // Kept item IDs dropped while adopting a box or removing another box.
    public required HashSet<MongoId> RemovedKeptIds { get; init; }
    // IDs of the current extra keys that leave the profile by mail.
    public required HashSet<MongoId> MailedIds { get; init; }
    // Old snapshot box ID -> adopted current box ID for snapshot list and insurance remapping.
    public required Dictionary<MongoId, MongoId> BoxAliases { get; init; }
    public required List<Item> Mail { get; init; }
}

// Keymaster keeps one Case and one Vault per profile and moves keys between them and the stash.
// A restore adopts the current Case/Vault and its snapshot keys by ID and mails keys that are not in the snapshot,
// so keys are neither duplicated nor lost and only one box of each template remains.
internal static class KeymasterCompat
{
    public const string MailMessage = "返还部分Keymaster模组管理的钥匙，其余已在仓库中进行还原。";
    public const long MailStorageSeconds = 172800;

    private const string CaseTemplateId = "6707ed1c4b4d4b6d00000001";
    private const string VaultTemplateId = "6707ed1c4b4d4b6d00000002";
    private const string KeyCategoryId = "543be5e94bdc2df1348b4568";

    private static readonly MongoId CaseTemplate = new(CaseTemplateId);
    private static readonly MongoId VaultTemplate = new(VaultTemplateId);
    private static readonly MongoId KeyCategory = new(KeyCategoryId);
    private static readonly HashSet<MongoId> Currencies =
    [
        new("5449016a4bdc2d6f028b456f"),
        new("5696686a4bdc2da3298b456a"),
        new("569668774bdc2da2298b4568"),
        new("5d235b4d86f7742e017bc88a")
    ];

    private sealed record SnapshotBox(List<Item> Branch, Item Box);

    public static KeymasterPlan? Plan(IReadOnlyDictionary<string, List<Item>> slots,
        IEnumerable<string> selectedKeys, IReadOnlyList<Item> currentItems, List<Item> kept,
        Func<MongoId, TemplateItem?> templateLookup)
    {
        var selected = selectedKeys.Distinct(StringComparer.Ordinal).ToList();
        List<SnapshotBox> boxes = [];
        HashSet<MongoId> snapshotItemIds = [];
        foreach (var key in selected)
        {
            if (!slots.TryGetValue(key, out var branch) || branch == null) continue;
            foreach (var item in branch)
            {
                snapshotItemIds.Add(item.Id);
                if (IsBox(item.Template)) boxes.Add(new SnapshotBox(branch, item));
            }
        }
        if (boxes.Count == 0) return null;

        Dictionary<MongoId, bool> keyCache = [];
        bool IsKey(MongoId template)
        {
            if (keyCache.TryGetValue(template, out var cached)) return cached;
            var isKey = !Currencies.Contains(template) && HasAncestor(template, KeyCategory, templateLookup);
            keyCache[template] = isKey;
            return isKey;
        }

        // Keys anywhere in the selected snapshot branches keep their captured IDs and leave no copies behind.
        HashSet<MongoId> snapshotKeyIds = [];
        foreach (var key in selected)
        {
            if (!slots.TryGetValue(key, out var branch) || branch == null) continue;
            foreach (var item in branch)
                if (IsKey(item.Template)) snapshotKeyIds.Add(item.Id);
        }

        var orderedBoxes = boxes
            .OrderBy(b => b.Box.Template.ToString(), StringComparer.Ordinal)
            .ThenBy(b => b.Box.Id.ToString(), StringComparer.Ordinal)
            .ToList();
        var templates = orderedBoxes.Select(b => b.Box.Template).Distinct().ToList();

        HashSet<MongoId> adoptedIds = [];
        Dictionary<MongoId, MongoId> boxAliases = [];
        HashSet<MongoId> claimedBoxes = [];
        foreach (var template in templates)
        {
            var templateBoxes = orderedBoxes.Where(b => b.Box.Template == template).ToList();
            var currentBoxes = currentItems.Where(i => i.Template == template)
                .OrderBy(i => i.Id.ToString(), StringComparer.Ordinal).ToList();
            Item?[] adoptedFor = new Item?[templateBoxes.Count];
            // Matching IDs pair before any alias choice so each snapshot box keeps its own current box.
            for (int index = 0; index < templateBoxes.Count; index++)
            {
                var box = templateBoxes[index];
                var exact = currentBoxes.FirstOrDefault(i =>
                    i.Id == box.Box.Id && !claimedBoxes.Contains(i.Id));
                if (exact == null) continue;
                claimedBoxes.Add(exact.Id);
                adoptedFor[index] = exact;
            }
            // An alias never takes a current box whose ID a snapshot item already uses.
            for (int index = 0; index < templateBoxes.Count; index++)
            {
                if (adoptedFor[index] != null) continue;
                var alias = currentBoxes.FirstOrDefault(i =>
                    !claimedBoxes.Contains(i.Id) && !snapshotItemIds.Contains(i.Id));
                if (alias == null) continue;
                claimedBoxes.Add(alias.Id);
                adoptedFor[index] = alias;
            }
            for (int index = 0; index < templateBoxes.Count; index++)
            {
                if (adoptedFor[index] is not { } adopted) continue;
                var box = templateBoxes[index];
                var oldId = box.Box.Id;
                adoptedIds.Add(adopted.Id);
                if (adopted.Id == oldId) continue;
                var oldIdText = oldId.ToString();
                foreach (var item in box.Branch)
                    if (item.Id != oldId && string.Equals(item.ParentId, oldIdText, StringComparison.OrdinalIgnoreCase))
                        item.ParentId = adopted.Id.ToString();
                box.Box.Id = adopted.Id;
                boxAliases[oldId] = adopted.Id;
            }
        }

        HashSet<MongoId> removedKeptIds = [];
        void RemoveFromKept(MongoId id)
        {
            for (int index = kept.Count - 1; index >= 0; index--)
            {
                if (kept[index].Id != id) continue;
                kept.RemoveAt(index);
                removedKeptIds.Add(id);
            }
        }

        // The adopted box and every other current box of a handled template make way for the snapshot tree.
        foreach (var template in templates)
        {
            foreach (var currentBox in currentItems.Where(i => i.Template == template))
            {
                RemoveFromKept(currentBox.Id);
                foreach (var descendant in Descendants(currentItems, currentBox.Id.ToString()))
                    RemoveFromKept(descendant.Id);
            }
        }
        // Snapshot keys keep their captured IDs wherever the current profile holds them.
        foreach (var keyId in snapshotKeyIds)
        {
            adoptedIds.Add(keyId);
            RemoveFromKept(keyId);
        }

        HashSet<MongoId> mailedIds = [];
        List<Item> mail = [];
        foreach (var template in templates)
        {
            foreach (var currentBox in currentItems.Where(i => i.Template == template)
                         .OrderBy(i => i.Id.ToString(), StringComparer.Ordinal))
            {
                foreach (var descendant in Descendants(currentItems, currentBox.Id.ToString()))
                {
                    if (!IsKey(descendant.Template) || snapshotKeyIds.Contains(descendant.Id)) continue;
                    if (!mailedIds.Add(descendant.Id)) continue;
                    mail.Add(CopyForMail(descendant));
                }
            }
        }

        return new KeymasterPlan
        {
            AdoptedIds = adoptedIds,
            RemovedKeptIds = removedKeptIds,
            MailedIds = mailedIds,
            BoxAliases = boxAliases,
            Mail = mail
        };
    }

    private static bool IsBox(MongoId template) => template == CaseTemplate || template == VaultTemplate;

    // A template is a key when KeyCategory is a parent, not when the template itself is the category.
    private static bool HasAncestor(MongoId template, MongoId ancestor, Func<MongoId, TemplateItem?> lookup)
    {
        HashSet<MongoId> visited = [];
        var current = template;
        while (!current.IsEmpty && visited.Add(current))
        {
            var item = lookup(current);
            if (item == null) return false;
            current = item.Parent;
            if (current == ancestor && current != template) return true;
        }
        return false;
    }

    private static List<Item> Descendants(IReadOnlyList<Item> items, string rootId)
    {
        var children = items.ToLookup(i => i.ParentId ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        List<Item> result = [];
        Queue<string> queue = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase) { rootId };
        queue.Enqueue(rootId);
        while (queue.Count > 0)
        {
            foreach (var child in children[queue.Dequeue()])
            {
                if (!visited.Add(child.Id.ToString())) continue;
                result.Add(child);
                queue.Enqueue(child.Id.ToString());
            }
        }
        return result;
    }

    // A mailed item is a root item; SPT's mail service adopts roots and replaces their IDs when the message is stored.
    private static Item CopyForMail(Item source)
    {
        // SPT's copy duplicates the mutable update graph; the root is rebased for the mail message.
        var copy = source.DeepCopy();
        copy.Id = new MongoId();
        copy.Template = source.Template;
        copy.ParentId = null;
        copy.SlotId = null;
        copy.Location = null;
        copy.Desc = source.Desc;
        copy.ExtensionData = CloneExtensions(source.ExtensionData);
        if (source.Upd?.ExtensionData is { } updExtensions && copy.Upd != null)
            copy.Upd.ExtensionData = CloneExtensions(updExtensions);
        return copy;
    }

#pragma warning disable CS8714 // SPT annotates extension-data keys as nullable strings.
    private static Dictionary<string?, object?>? CloneExtensions(
        IReadOnlyDictionary<string?, object?>? source)
    {
        if (source == null) return null;
        Dictionary<string?, object?> copy = new(source.Count);
        foreach (var (key, value) in source)
            copy[key] = CloneValue(value);
        return copy;
    }
#pragma warning restore CS8714

    private static object? CloneValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonElement element:
                return element.Clone();
            case JsonNode node:
                return node.DeepClone();
            case IReadOnlyDictionary<string, object?> dictionary:
            {
                Dictionary<string, object?> copy = new(dictionary.Count);
                foreach (var (key, item) in dictionary)
                    copy[key] = CloneValue(item);
                return copy;
            }
            case IList<object?> list:
            {
                List<object?> copy = new(list.Count);
                foreach (var item in list)
                    copy.Add(CloneValue(item));
                return copy;
            }
            default:
                return value;
        }
    }
}
