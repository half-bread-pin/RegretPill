using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Services.Commerce;

namespace RegretPill;

public interface IItemMailer
{
    void SendSystemMessage(MongoId sessionId, string message, List<Item> items, long maxStorageTimeSeconds);
}

[Injectable(InjectionType.Singleton)]
public sealed class ItemMailer(MailSendService mail) : IItemMailer
{
    public void SendSystemMessage(MongoId sessionId, string message, List<Item> items, long maxStorageTimeSeconds) =>
        mail.SendSystemMessageToPlayer(sessionId, message, items, maxStorageTimeSeconds);
}
