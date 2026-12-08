# ShiroBot.Plugin.RawMsg

Build the plugin with `dotnet build -c Release`. 支持 QQ（`qq`）和 QQ 官方机器人（`qq-official`）：发送 `#rawmsg` 查看这条消息的原始调试文本；
引用某条消息再发 `#rawmsg` 则查看被引用的那条。文本由适配器生成，插件不解析或定义 Proto 格式。
配套 Lagrange 输出 NT Msg 字段号、NtProto 字段名、类型、嵌套内容、未知字段与二进制 HEX，附完整原文 Base64。
QQ 结果以合并转发（聊天记录）发送，每 2000 字一个节点；完整内容同时写入插件日志，合并转发失败时逐段回复。

0.2.2 在 `qq` 平台优先通过 `IQRawMessageApi` 读取 `string?`，要求 ShiroBot／SDK 1.0.6（QQ Model ABI 1.4.0.0）。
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
