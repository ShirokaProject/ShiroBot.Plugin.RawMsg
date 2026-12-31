using System.Globalization;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

[assembly: RequiresShiroBotPackage("shirobot.model.qq", MinimumVersion = "1.0.6")]

namespace ShiroBot.Plugin.RawMsg;

[BotPlugin("ShiroBot.Plugin.RawMsg", Name = "RawMsg", Version = "0.2.6", Author = "greepar")]
public sealed class Plugin : PluginBase<PluginConfig>
{
    private const string Command = "#rawmsg";
    private const int ChunkSize = 2000;

    private readonly record struct Conversation(string Platform, string? Instance, string? Self, ChannelType Type, string Id)
    {
        public static Conversation From(MessageEvent message) =>
            new(message.Platform, message.InstanceId, message.SelfId, message.Channel.Type, message.Channel.Id);
    }

    private sealed class Capture(int count)
    {
        public int Remaining = count;
        public string? PromptId;
        public long ExpiresAt = long.MaxValue;
        public readonly HashSet<string> Seen = [];
    }

    private readonly Dictionary<Conversation, Capture> _captures = [];

    protected override Task OnUnloadAsync()
    {
        lock (_captures) _captures.Clear();
        return Task.CompletedTask;
    }

    protected override void ConfigureRoutes()
    {
        AllCommands.MapWhen(
            message => Settings.Enabled && message.Platform is "qq" or "qq-official" && ParseOffset(message.GetPlainText()) is not null,
            "#rawmsg [±N]（不引用时正数等待新消息）",
            HandleRawMsgAsync);
        Events.Map<MessageEvent>(ObserveAsync);
    }

    private async Task StartCaptureAsync(MessageEvent message, int count)
    {
        var key = Conversation.From(message);
        var capture = new Capture(count);
        lock (_captures)
        {
            foreach (var entry in _captures.Where(x => x.Value.ExpiresAt <= Environment.TickCount64).ToArray())
                _captures.Remove(entry.Key);
            _captures[key] = capture;
        }

        try
        {
            var target = count == 1 ? "下一条" : $"接下来的第 {count} 条";
            var prompt = await Context.Message.ReplyAsync(message, $"等待本会话{target}消息（5 分钟内，忽略本机器人和 RawMsg 命令）。");
            lock (_captures)
            {
                capture.PromptId = prompt.MessageId ?? "";
                capture.ExpiresAt = Environment.TickCount64 + 300_000;
            }
        }
        catch
        {
            lock (_captures)
                if (_captures.GetValueOrDefault(key) == capture) _captures.Remove(key);
            throw;
        }
    }

    private async Task ObserveAsync(MessageEvent message)
    {
        if (message.Sender.Id == message.SelfId) return;
        var key = Conversation.From(message);
        lock (_captures)
        {
            if (!_captures.TryGetValue(key, out var capture)) return;
            if (!Settings.Enabled || capture.ExpiresAt <= Environment.TickCount64)
            {
                _captures.Remove(key);
                return;
            }
            // 发送提示期间不计数。群聊可能在提示发送后才收到较早消息的事件。
            if (capture.PromptId is null || capture.PromptId == message.MessageId ||
                ParseOffset(message.GetPlainText()) is not null) return;
            if (message.Platform == "qq" && message.Channel.Type == ChannelType.Group &&
                ulong.TryParse(capture.PromptId, out var prompt) &&
                ulong.TryParse(message.MessageId, out var id) && id <= prompt) return;
            if (!capture.Seen.Add(message.MessageId) || --capture.Remaining > 0) return;
            _captures.Remove(key);
        }

        // 即使新消息本身带引用，也展示新消息。
        var api = message.Platform == "qq" ? Context.GetAdapterExtension<IQMessageApi>() : null;
        await SendReportAsync(message, message.MessageId, 0, api);
    }

    private static int? ParseOffset(string text)
    {
        text = text.Trim();
        if (text == Command) return 0;
        if (!text.StartsWith(Command, StringComparison.Ordinal) || !char.IsWhiteSpace(text[Command.Length]))
            return null;
        var arg = text[Command.Length..].Trim();
        return int.TryParse(arg, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static string DescribeOffset(int offset) =>
        $"向{(offset < 0 ? "前" : "后")}第 {Math.Abs(offset)} 条";

    private static async Task<string?> FindRelativeAsync(IQMessageApi api, QMessageScene scene,
        string peerId, ulong anchor, ulong commandId, int offset)
    {
        // Lagrange 的游标是包含在内的结束序号。只查命令之前的历史，按实际消息计数。
        const ulong size = 20;
        var forward = offset > 0;
        var remaining = Math.Abs(offset);
        var cursor = anchor;
        for (var page = 0; page < 10; page++)
        {
            if (forward ? cursor >= commandId - 1 : cursor <= 1) break;
            var count = Math.Min(size, forward ? commandId - 1 - cursor : cursor - 1);
            var end = forward ? cursor + count : cursor - 1;
            var (messages, _) = await api.GetHistoryMessagesAsync(scene, peerId,
                end.ToString(CultureInfo.InvariantCulture), (int)count);
            var ids = new SortedSet<ulong>();
            foreach (var item in messages)
                if (item.PeerId == peerId &&
                    ulong.TryParse(item.MessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    id > end - count && id <= end)
                    ids.Add(id);

            foreach (var id in forward ? ids.AsEnumerable() : ids.Reverse())
                if (--remaining == 0) return id.ToString(CultureInfo.InvariantCulture);

            cursor = forward ? end : end - count + 1;
        }
        return null;
    }

    private async Task HandleRawMsgAsync(MessageEvent message)
    {
        if (!Settings.Enabled) return;
        message.MarkHandled();

        if (ParseOffset(message.GetPlainText()) is not int offset) return;
        if (offset is < -100 or > 100)
        {
            await Context.Message.ReplyAsync(message, "偏移范围为 -100 到 +100，例如 #rawmsg -1 或 #rawmsg +1。");
            return;
        }

        var api = message.Platform == "qq" ? Context.GetAdapterExtension<IQMessageApi>() : null;
        var targetId = message.GetQuote()?.MessageId ?? message.MessageId;
        if (offset != 0)
        {
            if (offset > 0 && message.GetQuote() is null)
            {
                await StartCaptureAsync(message, offset);
                return;
            }
            var scene = ToScene(message.Channel.Type);
            if (api is null || scene == QMessageScene.Temp ||
                !ulong.TryParse(targetId, NumberStyles.None, CultureInfo.InvariantCulture, out var anchor) || anchor == 0 ||
                !ulong.TryParse(message.MessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var commandId) ||
                anchor > commandId)
            {
                await Context.Message.ReplyAsync(message, "仅支持按数字消息序号查询 QQ 群聊和好友历史。");
                return;
            }

            string? relativeId;
            try
            {
                relativeId = await FindRelativeAsync(api, scene, message.Channel.Id, anchor, commandId, offset);
            }
            catch (Exception ex)
            {
                BotLog.Info($"[RawMsg] 历史查询失败：{ex.GetType().Name}: {ex.Message}");
                await Context.Message.ReplyAsync(message, ex is NotSupportedException
                    ? "适配器不支持查询消息历史。" : "查询消息历史失败，请稍后重试。");
                return;
            }
            if (relativeId is null)
            {
                await Context.Message.ReplyAsync(message, $"在可查历史中未找到消息 {targetId} {DescribeOffset(offset)}。");
                return;
            }
            targetId = relativeId;
        }

        await SendReportAsync(message, targetId, offset, api);
    }

    private async Task SendReportAsync(MessageEvent message, string targetId, int offset, IQMessageApi? api)
    {
        var report = await BuildReportAsync(message, targetId, offset);
        BotLog.Info($"[RawMsg] {message.Channel.Id}/{targetId}\n{report}");

        if (message.Platform == "qq-official")
        {
            foreach (var chunk in Chunk(report, ChunkSize))
                await Context.Message.ReplyAsync(message, chunk);
            return;
        }

        if (api is not null)
        {
            var selfId = message.SelfId ?? "10000";
            try
            {
                var forward = ProtobufViews.TryCreate(report, out var views)
                    ? await CreateProtobufForwardAsync(api, message, targetId, views)
                    : CreateTextForward(selfId, report);
                await api.SendMessageAsync(ToScene(message.Channel.Type), message.Channel.Id, [forward]);
                return;
            }
            catch (Exception ex)
            {
                BotLog.Info($"[RawMsg] 合并转发发送失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        await Context.Message.ReplyAsync(message, "发送失败");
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
        string targetId, IReadOnlyList<ProtobufCard> views)
    {
        var selfId = message.SelfId ?? "10000";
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

    private async Task<string> BuildReportAsync(MessageEvent message, string targetId, int offset)
    {
        if (message.Platform == "qq-official") return await BuildOfficialReportAsync(message, targetId);

        var current = targetId == message.MessageId;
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
        sb.AppendLine(offset != 0 ? $"== {DescribeOffset(offset)}消息 {targetId} ==" :
            current ? "== 本条消息 ==" : $"== 被引用消息 {targetId} ==");
        if (rawFailure is not null) sb.AppendLine(rawFailure);
        if (current)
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

    private async Task<string> BuildOfficialReportAsync(MessageEvent message, string targetId)
    {
        var quote = targetId == message.MessageId ? null : message.GetQuote();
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
