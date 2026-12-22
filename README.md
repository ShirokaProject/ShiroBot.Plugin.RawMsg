# ShiroBot.Plugin.RawMsg

Build the plugin with `dotnet build -c Release`. 支持 QQ（`qq`）和 QQ 官方机器人（`qq-official`）：发送 `#rawmsg` 查看这条消息；
引用某条消息再发 `#rawmsg` 则查看被引用的那条。

对配套 Lagrange 的 `-- 原始 Msg / Base64 --` 输出，按 NtProto 的 `trpc.msg.olpush.Msg` 协议生成一个包含五条消息的合并转发：

1. 原始消息：保留发送者、时间以及文字、图片、嵌套聊天记录等可展示内容；无法读取时给出说明。
2. **原始 Incoming Segments**：显示原始 `QIncomingSegment` 的运行时类型及公开属性，紧跟在原始消息下方。
3. **Protobuf Annotated JSON**：底部 `Annotated PB`，包含协议名、字段号、字段名、类型和字段值。
4. **Protobuf Decoded JSON**：底部 `Decoded JSON`，使用数字字段号展示嵌套内容。
5. **Protobuf Raw Hex**：底部 `Raw Hex`，完整原始字节的十六进制。

原始消息下方的四条使用嵌套聊天记录卡片，点击可查看完整内容，每 2000 字拆成一条内层消息，卡片摘要仅预览开头。

使用配套 Lagrange 适配器时，打开 RawMsg 后最多再展开 3 层原聊天记录。更深的记录显示“聊天记录已达嵌套上限”，不再读取或上传其中的媒体。配套 Lagrange 将各层记录按文件名放进同一个转发包，一次提交。

JSON 保留未知字段、同字段的多次出现、64 位整数以及二进制数据；Annotated JSON 同时保留字节的 HEX / Base64 和可读 UTF-8。
协议文件来自用户提供的 `NtProto (1).7z`，来源和许可证见 `ntproto/NOTICE.md` 和 `ntproto/LICENSE`。
其他适配器格式或无效 Protobuf 保留原始调试文本的分段合并转发。完整调试文本同时写入插件日志，合并转发失败时逐段回复。

0.2.2 在 `qq` 平台优先通过 `IQRawMessageApi` 读取 `string?`，要求 ShiroBot／SDK 1.0.6（QQ Model ABI 1.4.0.0）。
插件使用运行时能力探测，因此可直接用公开 SDK 1.0.6 构建；宿主的 QQ Model 包含 `IQRawMessageApi`（ABI 1.4.0.0）时可显示三种 Protobuf 卡片，未提供该接口时使用消息模型回退。
配套 Lagrange 优先读取当前实例的消息缓存，未命中时查群聊／私聊历史；临时会话仅支持已缓存消息。
适配器未实现原始接口、没有返回内容或读取失败时，回退显示可获取的消息模型：本条消息的 `MessageEvent`
以及通过 `IQMessageApi.GetMessageAsync` 获取的 `QIncomingMessage`；引用消息只查询被引用的消息。
模型转储保留消息段的运行时类型和公开属性，标注为模型信息；消息查询不受支持或失败时会给出对应说明。

QQ 官方机器人展示收到的 `MessageEvent`，包括 `Raw` 中适配器提供的原始 JSON、openid 和消息段字段。
引用消息通过通用 `Context.Message.GetMessageAsync` 在来源实例和会话内查询，受官方适配器消息缓存限制；
未命中、查询不受支持或失败时，显示原因和可获取的引用信息。官方结果每 2000 字逐段回复。

离线验证：`dotnet run --project tests/ContractChecks -c Release`。

In Rider, select `ShiroBot` in the top-right run selector and set the IDE build
configuration to Debug. Use the same profile for Run or Debug: it starts the managed
host directly, so the Debug button can attach the .NET debugger for plugin/adapter
breakpoints and C# Hot Reload. Keep the configuration's build-before-launch step enabled.
Debug builds automatically prepare the host and install component DLLs with portable
symbols and no assembly merging before launch. Release builds retain distribution packaging.
After project creation, allow the template setup script to prepare the component and download
the matching host without starting it. On the CLI, use `--allow-scripts yes`; if your IDE skips
setup, the first Debug build prepares the host automatically. You can also prepare it separately
with `sh scripts/dev.sh --prepare` or `powershell -ExecutionPolicy Bypass -File scripts/dev.ps1 --prepare`.
New development hosts use port 7002; existing local configuration is preserved.

To try the plugin in a local ShiroBot host, run `sh scripts/dev.sh` on macOS/Linux or
`powershell -ExecutionPolicy Bypass -File scripts/dev.ps1` on Windows. The script builds the plugin,
downloads the host release matching the pinned `ShiroBot.SDK` version, installs the build output
into `.shirobot-dev/`, and starts the host. Pass host options after the script name, for example
`sh scripts/dev.sh`. The host and its local configuration stay in `.shirobot-dev/` and are
ignored by Git. When the pinned SDK version changes, only the host executable is replaced;
configuration, adapters and plugin data are kept.
Each run removes files that an earlier run copied but the build no longer produces; files the
plugin or host created in its directory are left alone. Re-run the script after changing the plugin; stop the host first.

The generated `.github/workflows/release.yml` builds the project on pushes and pull requests.
Before releasing, set the project `<Version>` and the `BotPlugin.Version` in `src/Plugin.cs` to the same version, then push a matching
tag such as `v1.0.0`. GitHub Actions will publish a ZIP and the plugin DLL to GitHub Releases.
The ZIP contains the complete Release build output; install the DLL directly only when no extra files
are needed. GitHub Actions must be enabled for the repository.

## First launch troubleshooting

If Rider reports an invalid executable path, build the project in Debug first and
check that `.shirobot-dev/host/<RID>/ShiroBot` (`ShiroBot.exe` on Windows) exists.
Host downloads require a published release matching the SDK product version. A 404 for
an unreleased SDK version requires a locally built matching host, not an older release.
Copy its publish output into that host directory and write the matching SDK product
version into `.host-version` to skip downloading. Keep the host executable permission.

Open `http://127.0.0.1:7002/dashboard/` after launch. The API login token is generated
in the development host's `config.toml` under `[api].token`. Configure and connect an
adapter instance before testing chat commands. See the host documentation's plugin
quick start for the complete Run/Debug and local development version setup.

AXAML preview support is enabled in Debug. Build once, then select this project in
Rider's AXAML preview project selector. The SDK generates the designer entry point
and runtime configuration; Debug keeps its dependencies. Existing projects must use
SDK 1.0.0 or newer and enable `ShiroBotAvaloniaPreviewerSupport` for Debug. Release
continues to use component packaging. Linked AXAML files must belong to this project
through its `AvaloniaXaml` items.

Run and Debug enable console input by default. Pass `--no-console` explicitly only when you want to disable console interaction.

Release builds verify the built DLL metadata and informational version against the evaluated project version. Tag builds also require the `v` tag version to match; a mismatch fails before packaging or publishing. The verifier reads PE metadata without executing component code.
