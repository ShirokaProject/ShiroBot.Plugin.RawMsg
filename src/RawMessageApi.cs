using System.Reflection;
using System.Runtime.ExceptionServices;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.RawMsg;

/// <summary>Discover the optional raw API at runtime, including hosts newer than the public SDK.</summary>
internal static class RawMessageApi
{
    private const string ContractName = "ShiroBot.Model.QQ.IQRawMessageApi";

    internal static async Task<string?> ReadAsync(IBotContext context, QMessageScene scene, string peerId, string messageId)
    {
        var contract = typeof(QMessageScene).Assembly.GetType(ContractName)
            ?? AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(ContractName))
                .FirstOrDefault(type => type is { IsInterface: true });
        if (contract is null) return null;

        Task<string?>? result;
        try
        {
            var getter = typeof(IBotContext).GetMethod(nameof(IBotContext.GetAdapterExtension))!.MakeGenericMethod(contract);
            var api = getter.Invoke(context, null);
            if (api is null) return null;
            var method = contract.GetMethod("GetRawMessageAsync",
                [typeof(QMessageScene), typeof(string), typeof(string), typeof(CancellationToken)])
                ?? throw new NotSupportedException("原始消息接口版本不受支持");
            result = method.Invoke(api, [scene, peerId, messageId, CancellationToken.None]) as Task<string?>;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        return result is null ? null : await result;
    }
}
