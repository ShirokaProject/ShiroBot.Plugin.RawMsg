using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

[assembly: RequiresShiroBotPackage("shirobot.model.qq", MinimumVersion = "1.0.7")]

namespace ShiroBot.Plugin.RawMsg;

[BotPlugin("ShiroBot.Plugin.RawMsg", Name = "RawMsg", Version = "0.2.0", Author = "greepar")]
public sealed class Plugin : PluginBase<PluginConfig>
{
    private const string Command = "#rawmsg";
    private const int ChunkSize = 2000;

    protected override void ConfigureRoutes()
    {
        AllCommands.MapWhen(
            message => message.Platform == "qq" && message.GetPlainText().Trim() == Command,
            "#rawmsg（仅 QQ）",
            HandleRawMsgAsync);
    }

    private async Task HandleRawMsgAsync(MessageEvent message)
    {
        if (!Settings.Enabled) return;

        var report = await BuildReportAsync(message);
        BotLog.Info($"[RawMsg] {message.Channel.Id}/{message.MessageId}\n{report}");

        var chunks = Chunk(report, ChunkSize).ToList();
        var api = Context.GetAdapterExtension<IQMessageApi>();
        if (api is not null)
        {
            var selfId = message.SelfId ?? "10000";
            var nodes = chunks
                .Select(chunk => new QForwardedMessage(selfId, "RawMsg", [new QOutgoingText(chunk)]))
                .ToList();
            var forward = new QOutgoingForward(nodes)
            {
                Title = "RawMsg",
                Summary = $"共 {chunks.Count} 段"
            };
            try
            {
                await api.SendMessageAsync(ToScene(message.Channel.Type), message.Channel.Id, [forward]);
                return;
            }
            catch (Exception ex)
            {
                BotLog.Info($"[RawMsg] 合并转发发送失败，改为逐段回复：{ex.GetType().Name}: {ex.Message}");
            }
        }

        foreach (var chunk in chunks)
            await Context.Message.ReplyAsync(message, chunk);
    }

    private async Task<string> BuildReportAsync(MessageEvent message)
    {
        // 引用了一条消息时，查看被引用的那条；否则查看 #rawmsg 本身。
        var quote = message.GetQuote();
        var targetId = quote?.MessageId ?? message.MessageId;
        var scene = ToScene(message.Channel.Type);

        var api = Context.GetAdapterExtension<IQRawMessageApi>();
        if (api is null)
            return "当前适配器未实现 IQRawMessageApi，无法读取原始消息调试信息。";
        try
        {
            var raw = await api.GetRawMessageAsync(scene, message.Channel.Id, targetId);
            return raw ?? $"未找到消息 {targetId} 的原始调试信息。";
        }
        catch (NotSupportedException ex)
        {
            return $"当前场景不支持读取原始消息：{ex.Message}";
        }
        catch (Exception ex)
        {
            return $"获取原始消息失败：{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static QMessageScene ToScene(ChannelType type) => type switch
    {
        ChannelType.Direct => QMessageScene.Friend,
        ChannelType.Other => QMessageScene.Temp,
        _ => QMessageScene.Group
    };

    private static IEnumerable<string> Chunk(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
    }
}

[ConfigModel]
public sealed class PluginConfig
{
    [ConfigField("是否响应 #rawmsg。", Label = "启用", Group = "general", GroupLabel = "常规", GroupOrder = 10, Order = 10)]
    public bool Enabled { get; set; } = true;
}
