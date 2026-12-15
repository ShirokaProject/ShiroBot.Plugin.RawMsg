#if !RAWMSG_USE_HOST_MODEL
// Opt-in fixture for testing an old SDK package without the optional host contract.
// This fixture is never compiled into the plugin.
namespace ShiroBot.Model.QQ;

public interface IQRawMessageApi
{
    Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default);
}
#endif
