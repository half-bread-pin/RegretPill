using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Options = RegretPill.Options;
using Path = System.IO.Path;

namespace RegretPill.Tests;

// The ending switch as it is compiled into the client plugin: texts, binding order, list placement,
// lock and settings payload, and the traces of the previous version that must be gone. The plugin
// itself needs the game to run, so its DLL is read, not executed.
internal static class ClientTextTests
{
    private const string ChineseName = "是否开启回退结局任务及进度功能";
    private const string ChineseDescription =
        "打开后，可以回退已达成的结局，但将自动开启保存和还原已完成任务功能，建议仅在开始结局任务前开启。";
    private const string EnglishName = "Restore ending quests and progress";
    private const string EnglishDescription =
        "When enabled, an achieved ending can be rolled back. But the function of saving and restoring completed tasks will be automatically enabled. It is recommended to only open it before starting the ending task.";
    private const string CompletedChineseName = "是否还原已完成任务进度";
    private const string Tag = "RegretPill.ConfigurationManagerAttributes";
    private const string BooleanEntry = "BepInEx.Configuration.ConfigEntry`1<System.Boolean>";
    private const string NullableFlag = "System.Nullable`1<System.Boolean>";

    private readonly record struct Row(string Zh, string En, string TipZh, string TipEn, int Section, int Order);

    public static Task Run(string runtime, string clientPath, Action<bool, string> check)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetFullPath(Path.Combine(runtime, "..", "BepInEx", "core")));
        using var client = AssemblyDefinition.ReadAssembly(clientPath,
            new ReaderParameters { AssemblyResolver = resolver });
        var module = client.MainModule;
        var plugin = module.Types.Single(t => t.BaseType?.FullName == "BepInEx.Unity.IL2CPP.BasePlugin");
        var literals = module.GetTypes()
            .SelectMany(t => t.Methods)
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand)
            .OfType<string>()
            .ToHashSet();

        check(literals.Contains(ChineseName),
            "client DLL user strings contain the exact Chinese name of the ending switch");
        check(literals.Contains(ChineseDescription),
            "client DLL user strings contain the exact Chinese description of the ending switch");
        check(literals.Contains(EnglishName),
            "client DLL user strings contain the English name of the ending switch");
        check(literals.Contains(EnglishDescription),
            "client DLL user strings contain the English description of the ending switch");

        // Every general setting is bound with its key as a string; the position of the strings is the
        // order of the bindings.
        var code = plugin.Methods.Single(m => m.Name == "BindSettings").Body.Instructions.ToList();
        var bound = code.Select(i => i.Operand).ToList();
        int Position(string text) => bound.FindIndex(value => Equals(value, text));
        check(Position(Options.RestoreCompletedQuests) >= 0 &&
              Position(Options.RestoreCompletedQuests) < Position(Options.RestoreEnding) &&
              Position(Options.RestoreEnding) < Position("RestoreButton"),
            "the ending switch is bound after the completed-quest switch and before the restore button");

        // The section and the order a row is listed under are the first two arguments of its Label call.
        var ending = Labels(plugin).Single(row => row.Zh == ChineseName);
        var completed = Labels(plugin).Single(row => row.Zh == CompletedChineseName);
        check(ending.Section == completed.Section && ending.Order == completed.Order - 1,
            "the ending switch sits in the section of the completed-quest switch with the order exactly one lower");
        check(ending.En == EnglishName && ending.TipZh == ChineseDescription && ending.TipEn == EnglishDescription,
            "the ending switch is labelled with its English name and both of its descriptions");

        var switches = new HashSet<string> { "Capture", "SaveOnTransit", "RestoreCompletedQuests", Options.RestoreEnding };
        var payload = module.Types.Single(t => t.Properties.Count == switches.Count &&
                                                     t.Properties.Select(p => p.Name).ToHashSet().SetEquals(switches));
        // An async method keeps its body in the MoveNext of a nested state machine.
        var pushed = module.GetTypes()
            .Where(t => t.DeclaringType?.FullName == plugin.FullName &&
                        t.Name.StartsWith("<PushSettingsAsync>", StringComparison.Ordinal))
            .SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Newobj)
            .Select(i => i.Operand).OfType<MethodReference>()
            .Select(m => m.DeclaringType.GetElementType().Name).ToList();
        check(pushed.Contains(payload.Name),
            "the settings sync payload carries the ending switch next to the other switches");

        // EnforceEnding as compiled: the receiver of set_Value is the completed-quest switch and the
        // argument is true, only while the ending switch is on and the completed-quest switch is off;
        // the value stored into the tag's ReadOnly is read from the ending switch.
        var enforce = plugin.Methods.Single(m => m.Name == "EnforceEnding").Body.Instructions.ToList();
        int set = Index(enforce, OpCodes.Callvirt, "set_Value");
        int argument = Before(enforce, set), receiver = Before(enforce, argument);
        int receiverArg = Before(enforce, receiver), secondBranch = Before(enforce, receiverArg);
        int secondValue = Before(enforce, secondBranch), secondHolder = Before(enforce, secondValue);
        int secondArg = Before(enforce, secondHolder), firstBranch = Before(enforce, secondArg);
        int firstValue = Before(enforce, firstBranch), firstHolder = Before(enforce, firstValue);
        int firstArg = Before(enforce, firstHolder);
        int store = Index(enforce, OpCodes.Stfld, "ReadOnly");
        int box = Before(enforce, store), read = Before(enforce, box);
        int endingSwitch = Before(enforce, read), tagHolder = Before(enforce, Before(enforce, endingSwitch));
        int afterWrite = set + 1;
        while (afterWrite < enforce.Count && enforce[afterWrite].OpCode == OpCodes.Nop) afterWrite++;
        int Target(int branch) => branch >= 0 && enforce[branch].Operand is Instruction target
            ? enforce.IndexOf(target) : -1;
        bool secondIsTrueBranch = secondBranch >= 0 &&
            (enforce[secondBranch].OpCode == OpCodes.Brtrue_S || enforce[secondBranch].OpCode == OpCodes.Brtrue);
        bool firstIsFalseBranch = firstBranch >= 0 &&
            (enforce[firstBranch].OpCode == OpCodes.Brfalse_S || enforce[firstBranch].OpCode == OpCodes.Brfalse);
        check(Is(enforce, set, OpCodes.Callvirt, "set_Value") &&
              enforce[set].Operand is MethodReference { DeclaringType.FullName: BooleanEntry } &&
              argument >= 0 && enforce[argument].OpCode == OpCodes.Ldc_I4_1 &&
              Is(enforce, receiver, OpCodes.Ldfld, "restoreCompletedQuests") &&
              receiverArg >= 0 && enforce[receiverArg].OpCode == OpCodes.Ldarg_0 &&
              secondIsTrueBranch &&
              Is(enforce, secondValue, OpCodes.Callvirt, "get_Value") &&
              Is(enforce, secondHolder, OpCodes.Ldfld, "restoreCompletedQuests") &&
              secondArg >= 0 && enforce[secondArg].OpCode == OpCodes.Ldarg_0 &&
              firstIsFalseBranch &&
              Is(enforce, firstValue, OpCodes.Callvirt, "get_Value") &&
              Is(enforce, firstHolder, OpCodes.Ldfld, "restoreEnding") &&
              firstArg >= 0 && enforce[firstArg].OpCode == OpCodes.Ldarg_0 &&
              Target(secondBranch) == afterWrite && Target(firstBranch) == afterWrite &&
              Is(enforce, store, OpCodes.Stfld, "ReadOnly") &&
              enforce[store].Operand is FieldReference { DeclaringType.FullName: Tag } &&
              module.GetType(Tag)!.Fields.Single(f => f.Name == "ReadOnly").FieldType.FullName == NullableFlag &&
              box >= 0 && enforce[box].OpCode == OpCodes.Newobj &&
              Is(enforce, read, OpCodes.Callvirt, "get_Value") &&
              Is(enforce, endingSwitch, OpCodes.Ldfld, "restoreEnding") &&
              Is(enforce, tagHolder, OpCodes.Ldfld, "completedTag"),
            "EnforceEnding sets the completed-quest switch to true through its ConfigEntry<bool>, only while the ending switch is on and the completed-quest switch is off, and copies the ending switch value into its row tag's read-only flag");

        // Label hides the Reset button of every row it tags. The completed-quest row stores false into
        // the HideDefaultButton of its tag.
        int shown = Index(code, OpCodes.Stfld, "HideDefaultButton");
        int wrapped = Before(code, shown), flag = Before(code, wrapped), holder = Before(code, flag);
        check(shown >= 0 && code[shown].Operand is FieldReference { DeclaringType.FullName: Tag } &&
              wrapped >= 0 && code[wrapped].OpCode == OpCodes.Newobj &&
              flag >= 0 && code[flag].OpCode == OpCodes.Ldc_I4_0 &&
              Is(code, holder, OpCodes.Ldfld, "completedTag"),
            "the tag of the completed-quest row shows the Reset button that Label hides");

        // The handler that BindSettings subscribes to ConfigFile.ConfigReloaded calls EnforceEnding.
        int subscribed = Index(code, OpCodes.Callvirt, "add_ConfigReloaded");
        int handler = Before(code, Before(code, subscribed));
        check(subscribed >= 0 &&
              code[subscribed].Operand is MethodReference { DeclaringType.FullName: "BepInEx.Configuration.ConfigFile" } &&
              handler >= 0 && code[handler].Operand is MethodReference subscribedHandler &&
              plugin.Methods.Any(m => m.FullName == subscribedHandler.FullName && m.HasBody &&
                  m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "EnforceEnding" })),
            "a config reload runs EnforceEnding again");

        // The handler that BindSettings subscribes to the ending switch's SettingChanged runs
        // EnforceEnding and requests a rebuild of the setting list.
        int endingChanged = -1;
        MethodDefinition? endingHandler = null;
        for (int i = 0; i < code.Count; i++)
        {
            if (!Is(code, i, OpCodes.Callvirt, "add_SettingChanged")) continue;
            int ctor = Before(code, i), load = Before(code, ctor);
            if (ctor < 0 || load < 0 || code[ctor].OpCode != OpCodes.Newobj ||
                code[load].OpCode != OpCodes.Ldftn || code[load].Operand is not MethodReference handlerRef) continue;
            int owner = Before(code, load);
            if (owner >= 0 && (code[owner].OpCode == OpCodes.Ldarg_0 || code[owner].OpCode == OpCodes.Ldnull))
                owner = Before(code, owner);
            if (!Is(code, owner, OpCodes.Ldfld, "restoreEnding")) continue;
            endingChanged = i;
            endingHandler = plugin.Methods.FirstOrDefault(m => m.FullName == handlerRef.FullName && m.HasBody);
            break;
        }
        var endingHandlerCode = endingHandler?.Body.Instructions.ToList() ?? new List<Instruction>();
        bool endingHandlerRunsEnforce = endingHandlerCode.Any(i => i.Operand is MethodReference { Name: "EnforceEnding" });
        bool endingHandlerRequestsRebuild = false;
        for (int i = 0; i < endingHandlerCode.Count; i++)
        {
            if (endingHandlerCode[i].OpCode != OpCodes.Ldc_I4_1) continue;
            int next = i + 1;
            while (next < endingHandlerCode.Count && endingHandlerCode[next].OpCode == OpCodes.Nop) next++;
            if (Is(endingHandlerCode, next, OpCodes.Stfld, "rebuild")) endingHandlerRequestsRebuild = true;
        }
        check(endingChanged >= 0 && endingHandler is not null && endingHandlerRunsEnforce && endingHandlerRequestsRebuild,
            "switching the ending setting runs EnforceEnding and requests a list rebuild");

        // Everything text-like that is compiled into the client: string literals, attribute arguments,
        // and the names of the types, members and assemblies it defines or references.
        var definitions = module.GetTypes();
        var arguments = Attributes(client).SelectMany(a =>
                a.ConstructorArguments.Select(c => c.Value).Concat(a.Properties.Select(p => p.Argument.Value)))
            .OfType<string>();
        var references = module.AssemblyReferences.Select(r => r.FullName)
            .Concat(module.GetTypeReferences().Select(t => t.FullName))
            .Concat(module.GetMemberReferences().Select(m => m.FullName));
        var names = definitions.Select(t => t.FullName)
            .Concat(definitions.SelectMany(t => t.Fields.Select(f => f.Name).Concat(t.Properties.Select(p => p.Name))
                .Concat(t.Events.Select(e => e.Name))
                .Concat(t.Methods.SelectMany(m => m.Parameters.Select(p => p.Name).Append(m.Name)))));
        var written = literals.Concat(arguments).Concat(references).Concat(names).ToList();
        check(written.All(t => !t.Contains("Icebreaker")), "client DLL strings and metadata do not mention Icebreaker");
        check(written.All(t => !t.Contains("4.1.7")), "client DLL strings and metadata do not mention 4.1.7");
        check(written.All(t => !t.Contains("com.SPT.singleplayer")),
            "client DLL strings and metadata do not mention the dependency GUID of the previous SPT version");
        return Task.CompletedTask;
    }

    // The Label calls of BindSettings whose arguments are all constants, read backwards from the
    // call: the drawer (null or a delegate of one method), four texts, the order, the section.
    private static IEnumerable<Row> Labels(TypeDefinition plugin)
    {
        var code = plugin.Methods.Single(m => m.Name == "BindSettings").Body.Instructions;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].Operand is not MethodReference { Name: "Label", DeclaringType: var owner } ||
                owner.FullName != plugin.FullName) continue;
            int arg = i;
            if (code[arg - 1].OpCode == OpCodes.Ldnull) arg--;
            else if (code[arg - 1].OpCode == OpCodes.Newobj && code[arg - 2].OpCode == OpCodes.Ldftn) arg -= 3;
            else continue;
            var texts = new string[4];
            int text;
            for (text = 3; text >= 0 && arg > 0 && code[arg - 1].OpCode == OpCodes.Ldstr; text--)
                texts[text] = (string)code[--arg].Operand!;
            if (text >= 0 || arg < 2 || Constant(code[arg - 1]) is not { } order ||
                Constant(code[arg - 2]) is not { } section) continue;
            yield return new Row(texts[0], texts[1], texts[2], texts[3], section, order);
        }
    }

    private static int? Constant(Instruction instruction)
    {
        Code op = instruction.OpCode.Code;
        if (op == Code.Ldc_I4 || op == Code.Ldc_I4_S) return Convert.ToInt32(instruction.Operand);
        return op >= Code.Ldc_I4_M1 && op <= Code.Ldc_I4_8 ? (int)op - (int)Code.Ldc_I4_0 : null;
    }

    // The custom attributes of the assembly, the module and every type and member defined in them.
    private static IEnumerable<CustomAttribute> Attributes(AssemblyDefinition client)
    {
        var module = client.MainModule;
        IEnumerable<ICustomAttributeProvider> members = module.GetTypes().SelectMany(t => t.Fields.Cast<ICustomAttributeProvider>()
            .Concat(t.Properties).Concat(t.Events).Concat(t.Methods).Concat(t.Methods.SelectMany(m => m.Parameters))
            .Prepend(t));
        return new ICustomAttributeProvider[] { client, module }.Concat(members).SelectMany(p => p.CustomAttributes);
    }

    private static int Index(List<Instruction> code, OpCode op, string member) =>
        code.FindIndex(i => i.OpCode == op && Named(i, member));

    private static bool Is(List<Instruction> code, int index, OpCode op, string member) =>
        index >= 0 && code[index].OpCode == op && Named(code[index], member);

    private static bool Named(Instruction instruction, string member) =>
        instruction.Operand is MemberReference { Name: var name } && name == member;

    // The instruction before the one at index, skipping the no-ops of a debug build; -1 when there is none.
    private static int Before(List<Instruction> code, int index)
    {
        while (--index >= 0 && code[index].OpCode == OpCodes.Nop) { }
        return index;
    }
}
