#if !RAWMSG_USE_HOST_MODEL
// Model the optional host contract while compiling tests against the public SDK,
// which predates it. This fixture is never compiled into the plugin.
namespace ShiroBot.Model.QQ;

public interface IQRawMessageApi
{
    Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default);
}
#endif
