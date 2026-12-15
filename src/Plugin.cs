using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

[assembly: RequiresShiroBotPackage("shirobot.model.qq", MinimumVersion = "1.0.6")]

namespace ShiroBot.Plugin.RawMsg;

[BotPlugin("ShiroBot.Plugin.RawMsg", Name = "RawMsg", Version = "0.2.4", Author = "greepar")]
public sealed class Plugin : PluginBase<PluginConfig>
{
    private const string Command = "#rawmsg";
    private const int ChunkSize = 2000;

    protected override void ConfigureRoutes()
    {
        AllCommands.MapWhen(
            message => message.Platform is "qq" or "qq-official" && message.GetPlainText().Trim() == Command,
            "#rawmsg（QQ / QQ 官方）",
            HandleRawMsgAsync);
    }

    private async Task HandleRawMsgAsync(MessageEvent message)
    {
        if (!Settings.Enabled) return;

        var report = await BuildReportAsync(message);
        BotLog.Info($"[RawMsg] {message.Channel.Id}/{message.MessageId}\n{report}");

        var api = message.Platform == "qq" ? Context.GetAdapterExtension<IQMessageApi>() : null;
        if (api is not null)
        {
            var selfId = message.SelfId ?? "10000";
            try
            {
                var forward = ProtobufViews.TryCreate(report, out var views)
                    ? await CreateProtobufForwardAsync(api, message, views)
                    : CreateTextForward(selfId, report);
                await api.SendMessageAsync(ToScene(message.Channel.Type), message.Channel.Id, [forward]);
                return;
            }
            catch (Exception ex)
            {
                BotLog.Info($"[RawMsg] 合并转发发送失败，改为逐段回复：{ex.GetType().Name}: {ex.Message}");
            }
        }

        foreach (var chunk in Chunk(report, ChunkSize))
            await Context.Message.ReplyAsync(message, chunk);
    }

    private static QOutgoingForward CreateTextForward(string selfId, string report)
    {
        var chunks = Chunk(report, ChunkSize).ToList();
        var nodes = chunks
            .Select(chunk => new QForwardedMessage(selfId, "RawMsg", [new QOutgoingText(chunk)]))
            .ToList();
        return new QOutgoingForward(nodes)
        {
            Title = "RawMsg",
            Summary = $"共 {chunks.Count} 段"
        };
    }

    private static async Task<QOutgoingForward> CreateProtobufForwardAsync(IQMessageApi api, MessageEvent message,
        IReadOnlyList<ProtobufCard> views)
    {
        var selfId = message.SelfId ?? "10000";
        var targetId = message.GetQuote()?.MessageId ?? message.MessageId;
        var (original, incomingSegments) = await OriginalMessage.CreateAsync(api, message, targetId);
        var nodes = new List<QForwardedMessage>
        {
            original,
            CreateDetailCard(selfId, "原始 Incoming Segments", "QIncomingSegment", FormatIncomingSegments(incomingSegments))
        };
        nodes.AddRange(views.Select(view => CreateDetailCard(selfId, view.Title, view.Footer, view.Content)));

        return new QOutgoingForward(nodes)
        {
            Title = "RawMsg"
        };
    }

    private static string FormatIncomingSegments(IReadOnlyList<QIncomingSegment>? segments) => segments switch
    {
        null => "适配器未返回这条消息的 QQ 入站模型，无法显示原始消息段。",
        { Count: 0 } => "[]",
        _ => string.Join("\n\n", segments.Select((segment, index) => $"[{index}] {ObjectDumper.Dump(segment)}"))
    };

    private static QForwardedMessage CreateDetailCard(string selfId, string title, string footer, string content) =>
        new(selfId, "RawMsg",
            [new QOutgoingForward(Chunk(content, ChunkSize)
                .Select(chunk => new QForwardedMessage(selfId, "RawMsg", [new QOutgoingText(chunk)]))
                .ToArray())
            {
                Title = title,
                Summary = footer,
                Prompt = $"[{title}]",
                Preview = [$"RawMsg: {Chunk(content, 100).FirstOrDefault()?.ReplaceLineEndings(" ")}"]
            }]);

    private async Task<string> BuildReportAsync(MessageEvent message)
    {
        if (message.Platform == "qq-official") return await BuildOfficialReportAsync(message);

        // 引用了一条消息时，查看被引用的那条；否则查看 #rawmsg 本身。
        var quote = message.GetQuote();
        var targetId = quote?.MessageId ?? message.MessageId;
        var scene = ToScene(message.Channel.Type);

        string? rawFailure = null;
        try
        {
            var raw = await RawMessageApi.ReadAsync(Context, scene, message.Channel.Id, targetId);
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        catch (NotSupportedException)
        {
            // 当前场景没有原始数据时，仍可尝试读取消息模型。
        }
        catch (Exception ex)
        {
            rawFailure = $"获取原始消息失败：{ex.GetType().Name}: {ex.Message}";
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(quote is null ? "== 本条消息 ==" : $"== 被引用消息 {targetId} ==");
        if (rawFailure is not null) sb.AppendLine(rawFailure);
        if (quote is null)
        {
            sb.AppendLine("-- MessageEvent（通用模型）--");
            sb.AppendLine(ObjectDumper.Dump(message));
        }

        sb.AppendLine("-- QIncomingMessage（QQ 模型，IQMessageApi.GetMessageAsync）--");
        var api = Context.GetAdapterExtension<IQMessageApi>();
        if (api is null)
        {
            sb.AppendLine("当前适配器未实现 IQMessageApi");
        }
        else
        {
            try
            {
                var model = await api.GetMessageAsync(scene, message.Channel.Id, targetId);
                sb.AppendLine(model is null ? "未找到该消息" : ObjectDumper.Dump(model));
            }
            catch (NotSupportedException)
            {
                sb.AppendLine("适配器不支持 GetMessageAsync");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"获取失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<string> BuildOfficialReportAsync(MessageEvent message)
    {
        var quote = message.GetQuote();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(quote is null ? "== 本条消息 ==" : $"== 被引用消息 {quote.MessageId} ==");

        MessageEvent? model = message;
        if (quote is not null)
        {
            model = null;
            try
            {
                model = message.InstanceId is { Length: > 0 } instanceId
                    ? await Context.Message.GetMessageAsync(new MessageReference(instanceId, message.Channel, quote.MessageId))
                    : await Context.Message.GetMessageAsync(message.Channel, quote.MessageId);
                if (model is null) sb.AppendLine("未找到该消息，可能未缓存或缓存已过期");
            }
            catch (NotSupportedException)
            {
                sb.AppendLine("适配器不支持 GetMessageAsync");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"获取失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        if (model is not null)
        {
            sb.AppendLine("-- MessageEvent（QQ 官方模型，Raw 保留适配器提供的原始数据）--");
            sb.AppendLine(ObjectDumper.Dump(model));
        }
        else
        {
            sb.AppendLine("-- QuoteSegment（可获取的引用信息）--");
            sb.AppendLine(ObjectDumper.Dump(quote));
        }

        return sb.ToString().TrimEnd();
    }

    private static QMessageScene ToScene(ChannelType type) => type switch
    {
        ChannelType.Direct => QMessageScene.Friend,
        ChannelType.Other => QMessageScene.Temp,
        _ => QMessageScene.Group
    };

    private static IEnumerable<string> Chunk(string text, int size)
    {
        for (var i = 0; i < text.Length;)
        {
            var length = Math.Min(size, text.Length - i);
            if (i + length < text.Length && char.IsHighSurrogate(text[i + length - 1]) && char.IsLowSurrogate(text[i + length]))
                length--;
            yield return text.Substring(i, length);
            i += length;
        }
    }
}

[ConfigModel]
public sealed class PluginConfig
{
    [ConfigField("是否响应 #rawmsg。", Label = "启用", Group = "general", GroupLabel = "常规", GroupOrder = 10, Order = 10)]
    public bool Enabled { get; set; } = true;
}
