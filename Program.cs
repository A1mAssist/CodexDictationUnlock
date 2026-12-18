using System.Diagnostics;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Concentus;
using Concentus.Enums;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

internal static class Program
{
    private const string AliyunCredentialTarget = "CodexDictation.Aliyun.ApiKey";
    private const string VolcengineCredentialTarget = "CodexDictation.Volcengine.ApiKey";
    internal const string TitleCredentialTarget = "CodexDictation.Title.ApiKey";
#if CONTEXT_PANEL_ONLY
    private static readonly bool ContextPanelOnly = true;
    private const string ProductName = "CodexContextPanel";
    private const string TokenPrefix = "codex-context-panel.";
#else
    private static readonly bool ContextPanelOnly = false;
    private const string ProductName = "CodexDictation";
    private const string TokenPrefix = "codex-dictation.";
#endif
    private const string LocalNetworkOptOut = "--disable-features=LocalNetworkAccessChecks,LocalNetworkAccessChecksWebSockets";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly ConditionalWeakTable<ClientWebSocket, CdpInbox> CdpInboxes = new();
    private static readonly JsonNode SkippedCdpMessage = JsonNode.Parse("""{"method":"skipped"}""")!;
    private static readonly ConcurrentDictionary<string, byte> VoiceWatchers = new(StringComparer.Ordinal);
    private static readonly Regex TitleCallRegex = new(
        @"await (?<native>(?<services>[$A-Za-z_][$\w]*)\.threadMetadataGeneration\?\.generateTitle\(\{hostId:(?<store>[$A-Za-z_][$\w]*)(?:\.getHostId\(\))?,prompt:(?<prompt>[$A-Za-z_][$\w]*\([^)]*\)),(?:maxTitleChars:[^,]+?,)?cwd:(?<cwd>[$A-Za-z_][$\w]*),readOnlyAppToolAllowlist:(?<allowlist>[$A-Za-z_][$\w]*),\.\.\.(?<conversation>[$A-Za-z_][$\w]*)\.serviceName===void 0\?\{\}:\{serviceName:\k<conversation>\.serviceName\}\}\))",
        RegexOptions.CultureInvariant);

    private sealed class CdpInbox
    {
        internal Queue<JsonNode> Messages { get; set; } = new();
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--self-test"]) return await SelfTestAsync();
            if (args is ["--patch-bundle", var patchUrl])
            {
                await PatchDictationBundleAndReloadCoreAsync(patchUrl, CancellationToken.None);
                return 0;
            }
            if (args is ["--patch-global", var globalPatchUrl])
            {
                await PatchGlobalDictationBundleAndReloadCoreAsync(globalPatchUrl, CancellationToken.None);
                return 0;
            }
            if (args is ["--patch-context", var contextPatchUrl])
            {
                await PatchContextPanelBundleAndReloadCoreAsync(contextPatchUrl, CancellationToken.None);
                return 0;
            }
            if (args is ["--patch-source", var patchKind])
            {
                await PatchSourceFromStdinAsync(patchKind);
                return 0;
            }
            if (args is ["--attach", var attachPortText] && int.TryParse(attachPortText, out var attachPort) && attachPort is > 0 and <= 65535)
            {
                HideConsole();
                await RunAsync(attachPort);
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Usage: CodexDictation [--self-test]");
            HideConsole();
            await RunAsync();
            return 0;
        }
        catch (Exception error)
        {
            Log(error.ToString());
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    // 这个进程只做一次性的 bundle 正则替换；用完就退出，避免几百 MB 的
    // ArrayPool 缓冲留在常驻 helper 里。
    private static async Task PatchSourceFromStdinAsync(string kind)
    {
        if (kind is not ("dictation" or "composer")) throw new ArgumentException("Unknown patch kind.", nameof(kind));
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var source = await input.ReadToEndAsync();
        var patched = kind == "composer" ? PatchComposerRegistration(source) : PatchDictationSource(source);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        await output.WriteAsync(patched);
    }

    private static async Task RunAsync(int? attachPort = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Codex Dictation requires Windows.");
        var existingHelpers = GetHelperProcesses();
        var existingCodex = GetCodexProcesses();
        if (attachPort is null)
        {
            if ((existingHelpers.Length > 0 || existingCodex.Length > 0) && !ConfirmRestartCodex(existingCodex.Length, existingHelpers.Length))
            {
                Log("User declined the restart confirmation; helper startup canceled.");
                return;
            }
            if (existingCodex.Length > 0) await CloseExistingCodexAsync(existingCodex);
            if (existingHelpers.Length > 0) await CloseExistingHelpersAsync(existingHelpers);
        }
        // 只对用户在确认对话框里同意关闭的那批进程做后续清理；启动期间用户自己拉起的
        // ChatGPT 进程不在名单里，最多等它，不会被杀。
        var confirmedCodexIds = existingCodex.Select(process => process.Id).ToHashSet();
        using var instance = new Mutex(true, $@"Local\{ProductName}", out var ownsMutex);
        if (!ownsMutex) throw new InvalidOperationException($"{ProductName} is already running.");
        var token = TokenPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        if (!ContextPanelOnly)
        {
            app.MapMethods("/config", ["OPTIONS"], context =>
            {
                AddCorsHeaders(context.Response);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            app.MapGet("/config", async context =>
            {
                AddCorsHeaders(context.Response);
                if (!IsConfigRequestAuthorized(context, token))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var config = LoadConfigOrNull();
                var provider = config?.Provider ?? "aliyun";
                var hasApiKey = provider == "doubaoime" || CredentialStore.Read(CredentialTarget(provider)) is not null;
                await context.Response.WriteAsJsonAsync(new
                {
                    provider,
                    workspaceId = config?.WorkspaceId ?? "",
                    volcResourceId = config?.VolcResourceId ?? "volc.seedasr.sauc.duration",
                    model = provider == "volcengine" ? "豆包大模型双向流式" : provider == "doubaoime" ? "豆包输入法（非官方）" : "qwen3-asr-flash-realtime",
                    language = config?.Language ?? "zh",
                    dictionary = config?.Dictionary ?? Array.Empty<string>(),
                    hasApiKey,
                    ready = config is not null && hasApiKey,
                    contextPanel = config?.ContextPanelEnabled ?? true,
                    title = new
                    {
                        mode = config?.TitleMode ?? "off",
                        baseUrl = config?.TitleBaseUrl ?? "",
                        model = config?.TitleModel ?? "",
                        wireApi = config?.TitleWireApi ?? "chat",
                        available = TitleGenerator.IsAvailable(config),
                        hasApiKey = CredentialStore.Read(TitleCredentialTarget) is not null
                    }
                });
            });
        }
        app.MapMethods("/context", ["OPTIONS"], context =>
        {
            AddCorsHeaders(context.Response);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        app.MapGet("/context", async context =>
        {
            AddCorsHeaders(context.Response);
            context.Response.Headers.CacheControl = "no-store";
            if (!IsConfigRequestAuthorized(context, token))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!ContextPanelOnly && LoadConfigOrNull() is { ContextPanelEnabled: false })
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "Context panel is disabled." });
                return;
            }
            var threadId = context.Request.Query["threadId"].ToString().Trim();
            var snapshot = ContextPanel.Build(threadId);
            if (snapshot is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "No rollout found for that thread." });
                return;
            }
            await context.Response.WriteAsJsonAsync(snapshot, JsonOptions);
        });
        if (!ContextPanelOnly)
        {
            app.MapPost("/config", async context =>
            {
                AddCorsHeaders(context.Response);
                if (!IsConfigRequestAuthorized(context, token))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (context.Request.ContentLength is > 65_536)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }
                try
                {
                    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    if (Encoding.UTF8.GetByteCount(body) > 65_536)
                    {
                        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                        return;
                    }
                    var request = JsonSerializer.Deserialize<ConfigRequest>(body, JsonOptions)
                        ?? throw new InvalidDataException("Invalid configuration request.");
                    var current = LoadConfigOrNull();
                    var provider = NormalizeProvider(request.Provider ?? current?.Provider);
                    var workspaceId = request.WorkspaceId?.Trim() ?? current?.WorkspaceId ?? "";
                    var volcResourceId = request.VolcResourceId?.Trim();
                    var asrRequest = request.Provider is not null || request.ApiKey is not null || request.WorkspaceId is not null || request.VolcResourceId is not null || request.Dictionary is not null;
                    if (asrRequest)
                    {
                        if (provider == "aliyun") ValidateWorkspaceId(workspaceId);
                        else if (provider == "volcengine") ValidateVolcResourceId(volcResourceId ?? current?.VolcResourceId ?? "volc.seedasr.sauc.duration");
                    }
                    var apiKey = request.ApiKey?.Trim() ?? "";
                    var credentialTarget = CredentialTarget(provider);
                    if (provider != "doubaoime" && apiKey.Length > 0)
                    {
                        if (apiKey.Length is < 8 or > 1024) throw new InvalidDataException("API key length is invalid.");
                        CredentialStore.Write(credentialTarget, apiKey);
                    }
                    else if (provider != "doubaoime" && asrRequest && CredentialStore.Read(credentialTarget) is null) throw new InvalidDataException("API key is required.");
                    var dictionary = (request.Dictionary ?? current?.Dictionary ?? Array.Empty<string>())
                        .Select(item => item.Trim())
                        .Where(item => item.Length > 0)
                        .Distinct(StringComparer.Ordinal)
                        .Take(200)
                        .ToArray();
                    var titleMode = NormalizeTitleMode(request.TitleMode ?? current?.TitleMode);
                    var titleWireApi = NormalizeTitleWireApi(request.TitleWireApi ?? current?.TitleWireApi);
                    var titleBaseUrl = (request.TitleBaseUrl ?? current?.TitleBaseUrl ?? "").Trim();
                    var titleModel = (request.TitleModel ?? current?.TitleModel ?? "").Trim();
                    if (titleBaseUrl.Length > 0 && (!Uri.TryCreate(titleBaseUrl, UriKind.Absolute, out var titleEndpoint) || titleEndpoint.Scheme is not ("http" or "https")))
                        throw new InvalidDataException("Title endpoint must be an absolute http(s) URL.");
                    if (titleMode == "custom" && (titleBaseUrl.Length == 0 || titleModel.Length == 0))
                        throw new InvalidDataException("Custom title mode requires an endpoint and a model.");
                    var contextPanelEnabled = request.ContextPanel ?? current?.ContextPanelEnabled ?? true;
                    var titleApiKey = request.TitleApiKey?.Trim() ?? "";
                    if (titleApiKey.Length > 0)
                    {
                        if (titleApiKey.Length is < 8 or > 1024) throw new InvalidDataException("Title API key length is invalid.");
                        CredentialStore.Write(TitleCredentialTarget, titleApiKey);
                    }
                    SaveConfig(new Config(workspaceId, current?.Language ?? "zh", dictionary, provider,
                        volcResourceId ?? current?.VolcResourceId ?? "volc.seedasr.sauc.duration",
                        titleMode, titleBaseUrl, titleModel, titleWireApi, contextPanelEnabled));
                    await context.Response.WriteAsJsonAsync(new { ready = true });
                }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new { error = error.Message });
                }
            });
            app.MapMethods("/title", ["OPTIONS"], context =>
            {
                AddCorsHeaders(context.Response);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            app.MapPost("/title", async context =>
            {
                AddCorsHeaders(context.Response);
                if (!IsConfigRequestAuthorized(context, token))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                try
                {
                    var request = JsonSerializer.Deserialize<TitleRequest>(await ReadBodyAsync(context, 65_536), JsonOptions)
                        ?? throw new InvalidDataException("Invalid title request.");
                    var prompt = request.Prompt?.Trim() ?? "";
                    if (prompt.Length is < 1 or > 32_768) throw new InvalidDataException("Title prompt is invalid.");
                    var config = LoadConfigOrNull();
                    if (config is null || config.TitleMode == "off") throw new InvalidDataException("Title routing is disabled.");
                    var result = await TitleGenerator.GenerateAsync(config, prompt, request.Model, request.Provider, context.RequestAborted);
                    if (result is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsJsonAsync(new { error = "Title provider is unavailable." });
                        return;
                    }
                    await context.Response.WriteAsJsonAsync(result);
                }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException or InvalidOperationException or HttpRequestException or TaskCanceledException)
                {
                    Log($"Title generation failed: {error.Message}");
                    context.Response.StatusCode = error is InvalidDataException ? StatusCodes.Status400BadRequest : StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsJsonAsync(new { error = error.Message });
                }
            });
            app.Map("/dictation", async context =>
            {
                Log($"Dictation WebSocket request: ws={context.WebSockets.IsWebSocketRequest}, protocols={context.Request.Headers.SecWebSocketProtocol}");
                if (!context.WebSockets.IsWebSocketRequest || !HasProtocol(context, "chatgpt-dictation") || !HasProtocol(context, token))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var config = LoadConfigOrNull();
                var apiKey = config is null || config.Provider == "doubaoime" ? null : CredentialStore.Read(CredentialTarget(config.Provider));
                if (config is null || (config.Provider != "doubaoime" && apiKey is null))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                using var socket = await context.WebSockets.AcceptWebSocketAsync("chatgpt-dictation");
                Log($"Dictation WebSocket accepted; provider={config.Provider}.");
                await new DictationSession(socket, config, apiKey).RunAsync(context.RequestAborted);
            });
        }
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.Single()
            ?? throw new InvalidOperationException("Local helper listener did not start.");
        var localPort = new Uri(address).Port;
        Log($"Helper listening on http://127.0.0.1:{localPort}.");
        var debugPort = attachPort ?? FreeLoopbackPort();
        if (attachPort is null) await ActivateCodexAsync(debugPort, confirmedCodexIds);
        else await WaitForCdpEndpointAsync(debugPort, TimeSpan.FromSeconds(10));
        var injectionTask = InjectLoopAsync(debugPort, localPort, token, app.Lifetime.ApplicationStopping);
        await WaitForCodexExitAsync(app.Lifetime.ApplicationStopping);
        app.Lifetime.StopApplication();
        try { await injectionTask; } catch (OperationCanceledException) { }
        await app.StopAsync();
    }

    private static bool HasProtocol(HttpContext context, string expected) =>
        context.Request.Headers.SecWebSocketProtocol.ToString().Split(',').Any(item => item.Trim() == expected);

    private static async Task InjectLoopAsync(int initialDebugPort, int helperPort, string token, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        var script = LoadInjectionScript(helperPort, token);
        var debugPort = initialDebugPort;
        var injectedTargets = new HashSet<string>(StringComparer.Ordinal);
        var bundlePatchedTargets = new HashSet<string>(StringComparer.Ordinal);
        var misses = 0;
        var recoveryOffered = false;
        var lastCodexPid = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var targets = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{debugPort}/json/list", cancellationToken))?.AsArray();
                var codexTargets = (targets ?? []).Where(IsCodexTarget).ToArray();
                var target = codexTargets.FirstOrDefault(item => !IsAvatarOverlay(item)) ?? codexTargets.FirstOrDefault();
                var wsUrl = target?["webSocketDebuggerUrl"]?.GetValue<string>();
                if (wsUrl is not null)
                {
                    foreach (var codexTarget in codexTargets)
                    {
                        var targetWs = codexTarget?["webSocketDebuggerUrl"]?.GetValue<string>();
                        if (targetWs is null || bundlePatchedTargets.Contains(targetWs)) continue;
                        if (ContextPanelOnly && IsAvatarOverlay(codexTarget))
                        {
                            bundlePatchedTargets.Add(targetWs);
                            continue;
                        }
                        try
                        {
                            if (ContextPanelOnly) await PatchContextPanelBundleAndReloadAsync(targetWs, cancellationToken);
                            else if (IsAvatarOverlay(codexTarget)) await PatchGlobalDictationBundleAndReloadAsync(targetWs, cancellationToken);
                            else await PatchDictationBundleAndReloadAsync(targetWs, cancellationToken);
                            bundlePatchedTargets.Add(targetWs);
                            injectedTargets.Remove(targetWs);
                            continue;
                        }
                        catch (Exception error)
                        {
                            // 客户端更新期间 bundle 可能短暂不匹配；继续重载只会把页面卡死。
                            Log($"Bundle patch skipped; keeping Codex running: {error.Message}");
                            bundlePatchedTargets.Add(targetWs);
                        }
                    }
                    foreach (var codexTarget in codexTargets)
                    {
                        var targetWs = codexTarget?["webSocketDebuggerUrl"]?.GetValue<string>();
                        if (!ContextPanelOnly && targetWs is not null && !IsAvatarOverlay(codexTarget))
                            _ = WatchVoiceBundleAsync(targetWs, script, cancellationToken);
                        if (targetWs is null || injectedTargets.Contains(targetWs) || (ContextPanelOnly && IsAvatarOverlay(codexTarget))) continue;
                        await InjectRuntimeAsync(targetWs, script, cancellationToken, !IsAvatarOverlay(codexTarget));
                        injectedTargets.Add(targetWs);
                        Log($"CDP runtime script attached to {codexTarget?["url"]?.GetValue<string>() ?? "Codex page"}.");
                    }
                    misses = 0;
                    recoveryOffered = false;
                }
                else misses++;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                misses++;
                // 端口死掉后每 3 秒重试一次；只在第一次和每分钟记一行，避免日志刷屏。
                if (misses == 1 || misses % 20 == 0)
                    Log($"CDP injection unavailable on port {debugPort}: {error.Message}");
            }
            var codexProcesses = GetCodexProcesses();
            var codexPid = codexProcesses.FirstOrDefault()?.Id ?? 0;
            var codexChanged = codexPid != lastCodexPid;
            foreach (var process in codexProcesses) process.Dispose();
            if (codexPid == 0 || (lastCodexPid != 0 && codexChanged)) recoveryOffered = false;
            lastCodexPid = codexPid;
            // 客户端自我更新会换掉带调试参数的进程，旧端口从此不再监听。
            // 连续失败 60 秒后问一次是否重启；重启后换新端口继续注入。
            if (misses >= 20 && !recoveryOffered)
            {
                recoveryOffered = true;
                if (await TryRecoverCdpAsync(debugPort, cancellationToken) is int recoveredPort)
                {
                    debugPort = recoveredPort;
                    misses = 0;
                    continue;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }
    }

    private static async Task<int?> TryRecoverCdpAsync(int debugPort, CancellationToken cancellationToken)
    {
        if (!CodexIsRunning() || await CdpRespondsAsync(debugPort, cancellationToken)) return null;
        if (!ConfirmRelaunchForInjection())
        {
            Log("CDP endpoint is gone and the user declined the restart; injection stays disabled.");
            return null;
        }
        try
        {
            var existing = GetCodexProcesses();
            var ids = existing.Select(process => process.Id).ToHashSet();
            Log($"CDP port {debugPort} is gone; restarting Codex to restore injection.");
            await CloseExistingCodexAsync(existing);
            var port = FreeLoopbackPort();
            await ActivateCodexAsync(port, ids);
            Log($"Codex restarted with CDP port {port}.");
            return port;
        }
        catch (Exception error)
        {
            Log($"Could not restore Codex CDP: {error.Message}");
            return null;
        }
    }

    private static async Task<bool> CdpRespondsAsync(int debugPort, CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await http.GetAsync($"http://127.0.0.1:{debugPort}/json/list", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { return false; }
    }

    private static bool ConfirmRelaunchForInjection()
    {
        const uint MbYesNo = 0x00000004;
        const uint MbIconQuestion = 0x00000020;
        const uint MbDefaultButton2 = 0x00000100;
        const uint MbSetForeground = 0x00010000;
        const uint MbTopMost = 0x00040000;
        var isChinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        var message = isChinese
            ? "ChatGPT 已更新或自行重启，调试端口已断开，听写和界面注入都已失效。\n\n是否现在重启 ChatGPT 恢复注入？未发送的输入会丢失。\n\n选择“否”将保持现状，本次运行不再询问。"
            : "ChatGPT was updated or restarted on its own, so the debug port is gone and injection is off.\n\nRestart ChatGPT now to restore dictation and the settings panel? Unsent input will be lost.\n\nChoose No to keep running without injection; you will not be asked again this session.";
        return MessageBox(IntPtr.Zero, message, ProductName, MbYesNo | MbIconQuestion | MbDefaultButton2 | MbSetForeground | MbTopMost) == 6;
    }

    private static async Task WaitForCodexExitAsync(CancellationToken cancellationToken)
    {
        var seenCodex = false;
        var launchDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        DateTime? missingSince = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var running = CodexIsRunning();
            if (running)
            {
                seenCodex = true;
                missingSince = null;
            }
            else if (missingSince is null)
            {
                missingSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - missingSince.Value >= TimeSpan.FromSeconds(60) && (seenCodex || DateTime.UtcNow >= launchDeadline))
            {
                Log("Codex processes absent for 60 seconds; stopping helper.");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    private static bool CodexIsRunning() => GetCodexProcesses().Length > 0;

    private static Process[] GetCodexProcesses() => Process.GetProcessesByName("ChatGPT");

    private static Process[] GetHelperProcesses() =>
        Process.GetProcesses().Where(process => process.Id != Environment.ProcessId && (process.ProcessName.StartsWith("CodexDictation", StringComparison.OrdinalIgnoreCase) || process.ProcessName.StartsWith("CodexContextPanel", StringComparison.OrdinalIgnoreCase))).ToArray();

    private static bool ConfirmRestartCodex(int processCount, int helperCount)
    {
        const uint MbYesNo = 0x00000004;
        const uint MbIconQuestion = 0x00000020;
        const uint MbDefaultButton2 = 0x00000100;
        const uint MbSetForeground = 0x00010000;
        const uint MbTopMost = 0x00040000;
        var isChinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        var title = ProductName;
        var message = isChinese
            ? ContextPanelOnly
                ? $"检测到 {processCount} 个 ChatGPT 进程和 {helperCount} 个现有 Helper 进程。\n\n是否关闭现有进程并重新启动，以注入上下文面板？\n\n选择“否”将退出，不会修改现有进程。"
                : $"检测到 {processCount} 个 ChatGPT 进程和 {helperCount} 个现有 Helper 进程。\n\n是否关闭现有进程并重新启动，以注入听写补丁？\n\n选择“否”将退出，不会修改现有进程。"
            : ContextPanelOnly
                ? $"Detected {processCount} ChatGPT process(es) and {helperCount} existing helper process(es).\n\nClose them and restart with the context panel?\n\nChoose No to exit without changing existing processes."
                : $"Detected {processCount} ChatGPT process(es) and {helperCount} existing helper process(es).\n\nClose them and restart with the dictation patch?\n\nChoose No to exit without changing existing processes.";
        return MessageBox(IntPtr.Zero, message, title, MbYesNo | MbIconQuestion | MbDefaultButton2 | MbSetForeground | MbTopMost) == 6;
    }

    private static async Task CloseExistingHelpersAsync(Process[] processes)
    {
        foreach (var process in processes)
        {
            try { if (!process.HasExited) process.CloseMainWindow(); } catch { }
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline && processes.Any(IsRunning)) await Task.Delay(100);
        foreach (var process in processes)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
        while (processes.Any(IsRunning)) await Task.Delay(100);
    }

    private static async Task CloseExistingCodexAsync(Process[] processes)
    {
        if (processes.Length == 0) return;
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited) process.CloseMainWindow();
            }
            catch { }
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && processes.Any(IsRunning)) await Task.Delay(250);
        if (!processes.Any(IsRunning)) return;
        foreach (var process in processes)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch { }
        }
        while (processes.Any(IsRunning)) await Task.Delay(100);
    }

    private static bool IsRunning(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    private static bool IsCodexTarget(JsonNode? target)
    {
        if (target?["type"]?.GetValue<string>() != "page" || target["webSocketDebuggerUrl"] is null) return false;
        var url = target["url"]?.GetValue<string>() ?? "";
        if (url.Equals("app://-/index.html", StringComparison.OrdinalIgnoreCase)) return true;
        if (url.StartsWith("app://-/index.html?", StringComparison.OrdinalIgnoreCase) &&
            !url.Contains("initialRoute=%2Fchatgpt%2Fquick-chat", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsAvatarOverlay(JsonNode? target) =>
        (target?["url"]?.GetValue<string>() ?? "").Contains("initialRoute=%2Favatar-overlay", StringComparison.OrdinalIgnoreCase);

    private static async Task InjectRuntimeAsync(string websocketUrl, string script, CancellationToken cancellationToken, bool checkPanel = true)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(websocketUrl), cancellationToken);
        await SendCdpAsync(socket, 1, "Runtime.enable", new { }, cancellationToken);
        await WaitForCdpResponseAsync(socket, 1, cancellationToken);
        await SendCdpAsync(socket, 2, "Page.setBypassCSP", new { enabled = true }, cancellationToken);
        await WaitForCdpResponseAsync(socket, 2, cancellationToken);
        await SendCdpAsync(socket, 3, "Page.addScriptToEvaluateOnNewDocument", new { source = script }, cancellationToken);
        await WaitForCdpResponseAsync(socket, 3, cancellationToken);
        await SendCdpAsync(socket, 4, "Runtime.evaluate", new { expression = script, awaitPromise = true, returnByValue = true }, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await WaitForCdpResponseAsync(socket, 4, timeout.Token);
        if (checkPanel)
        {
            // The panel mounts immediately, but a renamed Codex rail leaves no visible error.
            // Keep one confirmation so a future Codex update fails loudly in helper.log.
            try
            {
                await Task.Delay(1200, cancellationToken);
                await SendCdpAsync(socket, 5, "Runtime.evaluate", new { expression = "JSON.stringify({panel: !!document.getElementById('codex-context-panel'), err: window.__CODEX_CONTEXT_PANEL_MOUNT_ERROR__ || null, state: window.__CODEX_CONTEXT_PANEL_STATE__ || null})", returnByValue = true }, cancellationToken);
                using var panelTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                panelTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var panelState = await WaitForCdpResponseAsync(socket, 5, panelTimeout.Token);
                var value = panelState["result"]?["result"]?["value"]?.GetValue<string>() ?? "";
                JsonNode? state = null;
                try { state = JsonNode.Parse(value); } catch (JsonException) { }
                var mounted = state?["panel"]?.GetValue<bool>() == true;
                var status = state?["state"]?.GetValue<string>() ?? "";
                if (!mounted && status is "visible" or "error") Log($"Context panel did not mount: {value}");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Log("Context panel mount check timed out.");
            }
        }
    }

    // 客户端 window-manager 仍在 await loadURL("app://-/index.html") 时，我们发 Page.reload 会让那个
    // loadURL 以 ERR_ABORTED 结束，bootstrap 直接判失败并弹 "ChatGPT failed to start."。
    // 这里等首屏真正 load 完（客户端那次 loadURL 已 resolve）再 reload。
    private static async Task WaitForPageLoadedAsync(ClientWebSocket socket, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(maxWait);
        var token = budget.Token;
        // The window manager keeps bootstrapping after the frame reports load;
        // reloading during that window aborts its loadURL and the app exits.
        // Wait until the app shell has rendered and the route has held still.
        const string probe = "JSON.stringify({ready:document.readyState==='complete',booted:(()=>{const r=document.getElementById('root');return !r||r.childElementCount>0;})(),href:location.href})";
        var stableHref = "";
        var stableChecks = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await SendCdpAsync(socket, 11, "Runtime.evaluate", new { expression = probe, returnByValue = true }, token);
                var raw = (await WaitForCdpResponseAsync(socket, 11, token))["result"]?["result"]?["value"]?.GetValue<string>() ?? "";
                JsonNode? state = null;
                try { state = JsonNode.Parse(raw); } catch (JsonException) { }
                var ready = state?["ready"]?.GetValue<bool>() == true;
                var booted = state?["booted"]?.GetValue<bool>() == true;
                var href = state?["href"]?.GetValue<string>() ?? "";
                if (ready && booted && href.Length > 0)
                {
                    if (href == stableHref)
                    {
                        stableChecks += 1;
                        if (stableChecks >= 8) return;
                    }
                    else
                    {
                        stableHref = href;
                        stableChecks = 0;
                    }
                }
                else
                {
                    stableHref = "";
                    stableChecks = 0;
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // 换文档途中 Runtime.evaluate 会失败，继续轮询。
            }
            try { await Task.Delay(250, token); } catch (OperationCanceledException) { break; }
        }
        if (!cancellationToken.IsCancellationRequested) Log($"Codex page not load-complete within {maxWait.TotalSeconds:0}s; patching anyway.");
    }

    private static async Task<string> PatchSourceInChildAsync(string kind, string source, CancellationToken cancellationToken)
    {
        using var process = StartSelfProcess("--patch-source", kind);
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(source.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
        }
        catch
        {
            Kill(process);
            throw;
        }
        var output = await outputTask;
        var error = (await errorTask).Trim();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Bundle patch helper failed ({process.ExitCode}): {(error.Length == 0 ? "no details" : error)}");
        return output;
    }

    private static async Task RunPatchChildAsync(string mode, string argument, CancellationToken cancellationToken)
    {
        using var process = StartSelfProcess(mode, argument);
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            Kill(process);
            throw;
        }
        await outputTask;
        var error = (await errorTask).Trim();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Bundle patch helper failed ({process.ExitCode}): {(error.Length == 0 ? "no details" : error)}");
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static Process StartSelfProcess(params string[] arguments)
    {
        // 单文件发布时 Location 为空，退回当前 exe；普通构建/测试用 dotnet + dll。
#pragma warning disable IL3000
        var assemblyPath = Assembly.GetExecutingAssembly().Location;
#pragma warning restore IL3000
        var useDotnet = !string.IsNullOrEmpty(assemblyPath);
        var executable = useDotnet ? "dotnet" : Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable)) throw new InvalidOperationException("Helper executable path is unavailable.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (useDotnet) info.ArgumentList.Add(assemblyPath);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the bundle patch helper.");
    }

    private static readonly object BundlePatternCacheLock = new();
    private static string? BundlePatternCacheKey;
    private static string[] BundlePatternCache = [];

    // 客户端自更新会换成新的安装目录和 chunk 名；按 asar 路径 + 时间戳换缓存，
    // 否则重启到新版本后仍按旧 chunk 名拦截，一个包都打不上。
    private static string[] BundlePatterns()
    {
        var asar = FindAppAsar();
        var key = asar is null ? "" : asar + "|" + File.GetLastWriteTimeUtc(asar).Ticks;
        lock (BundlePatternCacheLock)
        {
            if (key == BundlePatternCacheKey) return BundlePatternCache;
            BundlePatternCache = DiscoverBundlePatterns();
            BundlePatternCacheKey = key;
            return BundlePatternCache;
        }
    }

    private static readonly string[] BundleMarkers =
    {
        "dictation-stream-connect-info",
        "disabledForWorkspace",
        "requiresFirstPartyInference",
        "global-dictation-hotkey-state",
        "configuredToggleHotkey",
        "insertDictationText",
        "AppServerManager RPC is not connected",
        "threadMetadataGeneration",
        "dictationStreaming",
        "prepareStreaming",
        "usesComposerModelRollout?void 0:"
    };

    private static readonly string[] LegacyBundlePatterns =
    {
        "*app-initial-*.js*",
        "*app-shared-*.js*",
        "*app-primary-*.js*",
        "*voice-settings*.js*",
        "*global-dictation-page-*.js*"
    };

    // 26.1029 起客户端换成 Vite 数字 chunk，按文件名匹配全部失效；改成到 app.asar 里按补丁锚点
    // 文本反查需要拦截的 chunk。
    private static string[] DiscoverBundlePatterns()
    {
        try
        {
            var asar = FindAppAsar();
            if (asar is null)
            {
                Log("Codex frontend archive not found; falling back to legacy bundle names.");
                return LegacyBundlePatterns;
            }
            var names = ScanAppBundles(asar);
            if (names.Length == 0)
            {
                Log("No patchable bundles found in " + Path.GetFileName(asar) + "; falling back to legacy bundle names.");
                return LegacyBundlePatterns;
            }
            Log("Patchable bundles: " + string.Join(", ", names));
            return names.Select(name => "*" + name + "*").ToArray();
        }
        catch (Exception error)
        {
            Log("Bundle discovery failed: " + error.Message);
            return LegacyBundlePatterns;
        }
    }

    private static object[] PatchBundlePatterns() =>
        BundlePatterns().Select(urlPattern => (object)new { urlPattern, requestStage = "Response" }).ToArray();

    private static string? FindAppAsar()
    {
        foreach (var process in GetCodexProcesses())
        {
            try
            {
                var module = process.MainModule?.FileName;
                if (module is null) continue;
                var asar = FindFrontendArchive(Path.Combine(Path.GetDirectoryName(module)!, "resources"));
                if (asar is not null) return asar;
            }
            catch { }
        }
        return null;
    }

    private static string? FindFrontendArchive(string resources)
    {
        // New clients ship renderer code separately; older clients keep it in app.asar.
        foreach (var name in new[] { "webview.asar", "app.asar" })
        {
            var path = Path.Combine(resources, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string[] ScanAppBundles(string asarPath)
    {
        using var stream = new FileStream(asarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        var head = new byte[16];
        stream.ReadExactly(head);
        var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
        if (headerLength is < 16 or > 64 * 1024 * 1024) throw new InvalidDataException("Unexpected app.asar header length.");
        var headerBytes = new byte[headerLength];
        stream.ReadExactly(headerBytes);
        var headerText = Encoding.UTF8.GetString(headerBytes);
        headerText = headerText[..(headerText.LastIndexOf('}') + 1)];
        using var header = JsonDocument.Parse(headerText);
        if (!header.RootElement.TryGetProperty("files", out var root) || !root.TryGetProperty("webview", out var webview)) return Array.Empty<string>();
        var markers = BundleMarkers.Select(Encoding.UTF8.GetBytes).ToArray();
        // JSON length excludes Pickle padding; payload starts after the full header block.
        var dataStart = 8L + BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        var names = new List<string>();
        Collect(webview);
        return names.ToArray();

        void Collect(JsonElement node)
        {
            if (!node.TryGetProperty("files", out var files)) return;
            foreach (var entry in files.EnumerateObject())
            {
                var value = entry.Value;
                if (value.TryGetProperty("files", out _))
                {
                    Collect(value);
                    continue;
                }
                if (!entry.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) continue;
                if (!value.TryGetProperty("size", out var sizeNode) || !value.TryGetProperty("offset", out var offsetNode)) continue;
                var size = sizeNode.GetInt64();
                if (size is < 20_000 or > 64L * 1024 * 1024) continue;
                if (!long.TryParse(offsetNode.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset)) continue;
                var buffer = new byte[size];
                stream.Position = dataStart + offset;
                stream.ReadExactly(buffer);
                foreach (var marker in markers)
                {
                    if (buffer.AsSpan().IndexOf(marker) < 0) continue;
                    names.Add(entry.Name);
                    break;
                }
            }
        }
    }

    private static async Task<string> ReadPausedBundleAsync(ClientWebSocket socket, string requestId, CancellationToken token)
    {
        await SendCdpAsync(socket, 3, "Fetch.getResponseBody", new { requestId }, token);
        var response = await WaitForCdpResponseAsync(socket, 3, token);
        var body = response["result"]?["body"]?.GetValue<string>() ?? throw new InvalidDataException("Codex bundle body missing.");
        return response["result"]?["base64Encoded"]?.GetValue<bool>() == true ? Encoding.UTF8.GetString(Convert.FromBase64String(body)) : body;
    }

    private static async Task FulfillBundleAsync(ClientWebSocket socket, JsonNode paused, string requestId, string patched, CancellationToken token)
    {
        var headers = (paused["params"]?["responseHeaders"]?.AsArray() ?? [])
            .Where(header => !new[] { "content-length", "content-encoding", "transfer-encoding", "connection" }.Contains(header?["name"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(header => new { name = header!["name"]!.GetValue<string>(), value = header["value"]!.GetValue<string>() }).ToArray();
        await SendCdpAsync(socket, 5, "Fetch.fulfillRequest", new
        {
            requestId,
            responseCode = paused["params"]?["responseStatusCode"]?.GetValue<int>() ?? 200,
            responseHeaders = headers,
            body = Convert.ToBase64String(Encoding.UTF8.GetBytes(patched))
        }, token);
        await WaitForCdpResponseAsync(socket, 5, token);
    }

    private static async Task ReleasePausedRequestsAsync(ClientWebSocket socket, HashSet<string> pausedRequests)
    {
        foreach (var pausedId in pausedRequests)
        {
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendCdpAsync(socket, 7, "Fetch.continueResponse", new { requestId = pausedId }, recovery.Token);
                await WaitForCdpResponseAsync(socket, 7, recovery.Token);
            }
            catch
            {
                try
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await SendCdpAsync(socket, 7, "Fetch.continueRequest", new { requestId = pausedId }, recovery.Token);
                }
                catch { }
            }
        }
        try
        {
            using var disable = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendCdpAsync(socket, 6, "Fetch.disable", new { }, disable.Token);
        }
        catch { }
    }

    private static string BundleName(string url) => url[(url.LastIndexOf('/') + 1)..];

    private static void ValidateBundlePatch(string source, string patched)
    {
        if (ContainsDictationCapabilityGate(source)) ValidateDictationCapabilityPatch(patched);
        if (source.Contains("dictation-stream-connect-info", StringComparison.Ordinal) && source.Contains("websocketUrl", StringComparison.Ordinal) && !patched.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal))
            throw new InvalidDataException("Codex dictation connect-info injection point was not patched.");
        if (source.Contains("dictation_surface", StringComparison.Ordinal) && source.Contains("websocketUrl", StringComparison.Ordinal) && !patched.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal))
            throw new InvalidDataException("Codex dictation stream connect-info call was not patched.");
        if (source.Contains("threadMetadataGeneration?.generateTitle", StringComparison.Ordinal) &&
            !string.Equals(source, PatchTitleRouter(source), StringComparison.Ordinal) &&
            !patched.Contains("__CODEX_TITLE_ROUTER__", StringComparison.Ordinal))
            throw new InvalidDataException("Codex title router injection point was not patched.");
        if (NativeDictationTransportPattern.IsMatch(patched))
            throw new InvalidDataException("Codex native dictation transport was not disabled.");
    }

    private static Task PatchDictationBundleAndReloadAsync(string websocketUrl, CancellationToken cancellationToken) =>
        RunPatchChildAsync("--patch-bundle", websocketUrl, cancellationToken);

    private static Task PatchContextPanelBundleAndReloadAsync(string websocketUrl, CancellationToken cancellationToken) =>
        RunPatchChildAsync("--patch-context", websocketUrl, cancellationToken);

    private static async Task PatchDictationBundleAndReloadCoreAsync(string websocketUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // 60s = 首屏等待上限 20s + 原有的 40s 打补丁预算。
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(websocketUrl), token);
        await WaitForPageLoadedAsync(socket, TimeSpan.FromSeconds(20), token);
        await SendCdpAsync(socket, 9, "Network.enable", new { }, token);
        await WaitForCdpResponseAsync(socket, 9, token);
        await SendCdpAsync(socket, 10, "Network.setCacheDisabled", new { cacheDisabled = true }, token);
        await WaitForCdpResponseAsync(socket, 10, token);
        await SendCdpAsync(socket, 8, "Page.setBypassCSP", new { enabled = true }, token);
        await WaitForCdpResponseAsync(socket, 8, token);
        await SendCdpAsync(socket, 7, "Runtime.enable", new { }, token);
        await WaitForCdpResponseAsync(socket, 7, token);
        var patterns = PatchBundlePatterns();
        if (patterns.Length == 0)
        {
            Log("No patchable bundles were found; bundle patch skipped.");
            return;
        }
        await SendCdpAsync(socket, 1, "Fetch.enable", new { patterns }, token);
        await WaitForCdpResponseAsync(socket, 1, token);
        await SendCdpAsync(socket, 2, "Page.reload", new { ignoreCache = true }, token);
        var pausedRequests = new HashSet<string>(StringComparer.Ordinal);
        var patchedGate = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        try
        {
            while (true)
            {
                var window = deadline - DateTime.UtcNow;
                // 门打上以后只再等 3s 收尾，晚到的 chunk 交给常驻 watcher。
                if (patchedGate && window > TimeSpan.FromSeconds(3)) window = TimeSpan.FromSeconds(3);
                if (window <= TimeSpan.Zero) break;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(window);
                JsonNode? paused;
                try { paused = await ReceiveCdpMessageAsync(socket, 8 * 1024 * 1024, wait.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
                if (paused?["method"]?.GetValue<string>() != "Fetch.requestPaused") continue;
                var requestId = paused["params"]?["requestId"]?.GetValue<string>();
                if (requestId is null) continue;
                pausedRequests.Add(requestId);
                var url = paused["params"]?["request"]?["url"]?.GetValue<string>() ?? "";
                try
                {
                    var source = await ReadPausedBundleAsync(socket, requestId, token);
                    var patched = PatchComposerRegistration(PatchDictationSource(source));
                    ValidateBundlePatch(source, patched);
                    await FulfillBundleAsync(socket, paused, requestId, patched, token);
                    if (ContainsDictationCapabilityGate(source)) patchedGate = true;
                    Log((string.Equals(source, patched, StringComparison.Ordinal) ? "Bundle unchanged: " : "Bundle patched: ") + BundleName(url));
                }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    // 单个 chunk 打不上就放行原始响应，别让页面一直停在 Fetch 暂停里。
                    Log("Bundle patch skipped for " + BundleName(url) + ": " + error.Message);
                    try { await SendCdpAsync(socket, 4, "Fetch.continueRequest", new { requestId }, token); } catch { }
                }
                pausedRequests.Remove(requestId);
            }
            if (!patchedGate) throw new InvalidDataException("Dictation capability gate was not patched; only the runtime UI can be attached.");
        }
        finally
        {
            await ReleasePausedRequestsAsync(socket, pausedRequests);
        }
    }

    private static async Task PatchContextPanelBundleAndReloadCoreAsync(string websocketUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(websocketUrl), token);
        await WaitForPageLoadedAsync(socket, TimeSpan.FromSeconds(20), token);
        await SendCdpAsync(socket, 9, "Network.enable", new { }, token);
        await WaitForCdpResponseAsync(socket, 9, token);
        await SendCdpAsync(socket, 10, "Network.setCacheDisabled", new { cacheDisabled = true }, token);
        await WaitForCdpResponseAsync(socket, 10, token);
        var patterns = PatchBundlePatterns();
        if (patterns.Length == 0)
        {
            Log("No patchable bundles were found; context panel bundle patch skipped.");
            return;
        }
        await SendCdpAsync(socket, 1, "Fetch.enable", new { patterns }, token);
        await WaitForCdpResponseAsync(socket, 1, token);
        await SendCdpAsync(socket, 2, "Page.reload", new { ignoreCache = true }, token);
        var pausedRequests = new HashSet<string>(StringComparer.Ordinal);
        var patchedBridge = false;
        try
        {
            while (!patchedBridge)
            {
                var paused = await ReceiveCdpMessageAsync(socket, 8 * 1024 * 1024, token);
                if (paused?["method"]?.GetValue<string>() != "Fetch.requestPaused") continue;
                var requestId = paused["params"]?["requestId"]?.GetValue<string>();
                if (requestId is null) continue;
                pausedRequests.Add(requestId);
                var url = paused["params"]?["request"]?["url"]?.GetValue<string>() ?? "";
                try
                {
                    var source = await ReadPausedBundleAsync(socket, requestId, token);
                    var patched = PatchContextPanelSource(source);
                    if (!string.Equals(source, patched, StringComparison.Ordinal)) patchedBridge = true;
                    await FulfillBundleAsync(socket, paused, requestId, patched, token);
                    Log((patchedBridge ? "Bundle patched: " : "Bundle unchanged: ") + BundleName(url) + " (context panel bridge).");
                }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    Log("Context panel bundle patch skipped for " + BundleName(url) + ": " + error.Message);
                    try { await SendCdpAsync(socket, 4, "Fetch.continueRequest", new { requestId }, token); } catch { }
                }
                pausedRequests.Remove(requestId);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log("Context panel bundle patch window expired; runtime injection continues.");
        }
        finally
        {
            await ReleasePausedRequestsAsync(socket, pausedRequests);
        }
    }

    private static async Task WatchVoiceBundleAsync(string websocketUrl, string script, CancellationToken cancellationToken)
    {
        if (!VoiceWatchers.TryAdd(websocketUrl, 0)) return;
        try
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri(websocketUrl), cancellationToken);
            // New-document scripts belong to the CDP session; keep their owner connected across reloads.
            await SendCdpAsync(socket, 8, "Page.enable", new { }, cancellationToken);
            await WaitForCdpResponseAsync(socket, 8, cancellationToken);
            await SendCdpAsync(socket, 6, "Page.addScriptToEvaluateOnNewDocument", new { source = script }, cancellationToken);
            await WaitForCdpResponseAsync(socket, 6, cancellationToken);
            await SendCdpAsync(socket, 7, "Runtime.evaluate", new { expression = script, returnByValue = true }, cancellationToken);
            await WaitForCdpResponseAsync(socket, 7, cancellationToken);
            var patterns = PatchBundlePatterns();
            if (patterns.Length == 0)
            {
                Log("No patchable bundles were found; late bundle watcher stays idle.");
                return;
            }
            await SendCdpAsync(socket, 1, "Fetch.enable", new { patterns }, cancellationToken);
            await WaitForCdpResponseAsync(socket, 1, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var paused = await ReceiveCdpMessageAsync(socket, 8 * 1024 * 1024, cancellationToken);
                if (paused?["method"]?.GetValue<string>() != "Fetch.requestPaused") continue;
                var requestId = paused["params"]?["requestId"]?.GetValue<string>();
                if (requestId is null) continue;
                var url = paused["params"]?["request"]?["url"]?.GetValue<string>() ?? "";
                try
                {
                    var source = await ReadPausedBundleAsync(socket, requestId, cancellationToken);
                    var patched = PatchComposerRegistration(PatchDictationSource(source));
                    ValidateBundlePatch(source, patched);
                    await FulfillBundleAsync(socket, paused, requestId, patched, cancellationToken);
                    Log((string.Equals(source, patched, StringComparison.Ordinal) ? "Bundle unchanged: " : "Bundle patched: ") + BundleName(url) + " (late load)");
                }
                catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Log("Late bundle patch skipped for " + BundleName(url) + ": " + error.Message);
                    try { await SendCdpAsync(socket, 4, "Fetch.continueRequest", new { requestId }, cancellationToken); } catch { }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { Log("Voice bundle watcher stopped: " + error.Message); }
        finally { VoiceWatchers.TryRemove(websocketUrl, out _); }
    }

    private const string DictationCapabilityGate = "return{isLoading:a,isError:!1,isCapable:!a&&n&&i===`chatgpt`}";
    // 26.1029 的 dictation 能力门改成比较 authMethod 且用双引号。
    private const string DictationAuthGate = "return{isLoading:a,isError:!1,isCapable:!a&&n&&\"chatgpt\"===i}";
    private const string GlobalDictationCapabilityGate = "return{isLoading:t,isError:!1,isCapable:!t&&(n!=null||i===!1)&&(n!==`chatgpt`||r!==!1)}";
    private const string GlobalDictationCapabilityGateV2 = "return{isLoading:t,isError:!1,isCapable:!t&&(null!=n||!1===i)&&(\"chatgpt\"!==n||!1!==r)}";
    // 26.1016.8622 起，ChatGPT 输入框的听写按钮走 dictation.chatgpt，不再走 dictation.composer。
    private const string ChatGptDictationCapabilityGate = "if(n.isLoading||n.isError||!n.enabled)return{isLoading:n.isLoading,isError:n.isError,isCapable:!1};let r=n.workspaceRestrictionLoading;return{isLoading:r,isError:!1,isCapable:!r&&!n.disabledForWorkspace}";
    // dictation 父能力带 requiresFirstPartyInference；API Key + 自定义 provider 会被它挡掉。
    private const string DictationFirstPartyGate = "dictation:{accessPolicy:`workspace-dictation`,requiresFirstPartyInference:!0,";
    private const string DictationFirstPartyUnlocked = "dictation:{accessPolicy:`workspace-dictation`,requiresFirstPartyInference:!1,";
    private static readonly Regex NativeDictationTransportPattern = new(
        @"(?<name>[$A-Za-z_][$\w]*)=(?<host>[$A-Za-z_][$\w]*)\.appServices\?\.dictationStreaming(?=[;,])",
        RegexOptions.CultureInvariant);

    private static string PatchAppServerBridge(string source)
    {
        source = Regex.Replace(source,
            @"function (?<function>[$A-Za-z_][$\w]*)\((?<scope>[$A-Za-z_][$\w]*),(?<host>[$A-Za-z_][$\w]*)\)\{let (?<manager>[$A-Za-z_][$\w]*)=\k<scope>\.get\((?<managerAtom>[$A-Za-z_][$\w]*)\);if\(\k<manager>==null\)throw Error\(`AppServerManager RPC is not connected`\);return \k<manager>\.forHost\(\k<host>\)\}",
            "function ${function}(${scope},${host}){let ${manager}=${scope}.get(${managerAtom});if(${manager}==null)throw Error(`AppServerManager RPC is not connected`);let codexDictationClient=${manager}.forHost(${host});(globalThis.__CODEX_DICTATION_APP_SERVERS__??=new Map).set(${host},codexDictationClient);globalThis.__CODEX_DICTATION_APP_SERVER__=codexDictationClient;return codexDictationClient}",
            RegexOptions.CultureInvariant);
        // 26.1007 can return a manager client, a direct RPC client, or a deferred client.
        source = Regex.Replace(source,
            @"function (?<function>[$A-Za-z_][$\w]*)\((?<scope>[$A-Za-z_][$\w]*),(?<host>[$A-Za-z_][$\w]*)\)\{(?<body>try\{var (?<disposal>[$A-Za-z_][$\w]*)=[$A-Za-z_][$\w]*\(\);let (?<state>[$A-Za-z_][$\w]*)=\k<scope>\.get\([$A-Za-z_][$\w]*,\k<host>\),(?<manager>[$A-Za-z_][$\w]*)=\k<scope>\.get\([$A-Za-z_][$\w]*\);if\(\k<manager>!=null&&\k<state>\.status!==`disconnected`[\s\S]*?finally\{\k<disposal>\.d\(\)\})\}",
            "function ${function}(${scope},${host}){let codexDictationClient=(()=>{${body}})();(globalThis.__CODEX_DICTATION_APP_SERVERS__??=new Map).set(${host},codexDictationClient);globalThis.__CODEX_DICTATION_APP_SERVER__=codexDictationClient;return codexDictationClient}",
            RegexOptions.CultureInvariant);
        // 26.1029 起 AppServer 客户端改成 (store, host) 形式，包一层把返回的 client 暴露到 window。
        var modernBridge = Regex.Match(source, @"function (?<fn>[$A-Za-z_][$\w]*)\((?<scope>[$A-Za-z_][$\w]*),(?<host>[$A-Za-z_][$\w]*)\)\{let [$A-Za-z_][$\w]*=\{stack:\[\],error:void 0,hasError:!1\};try\{", RegexOptions.CultureInvariant);
        while (modernBridge.Success)
        {
            var bodyStart = modernBridge.Success ? source.IndexOf('{', modernBridge.Index) : -1;
            var bodyEnd = bodyStart < 0 ? -1 : FindBlockEnd(source, bodyStart);
            if (bodyEnd > 0 && source[(bodyStart + 1)..bodyEnd].Contains(".forHost(", StringComparison.Ordinal))
            {
                var name = modernBridge.Groups["fn"].Value;
                var scope = modernBridge.Groups["scope"].Value;
                var host = modernBridge.Groups["host"].Value;
                var body = source[(bodyStart + 1)..bodyEnd];
                var wrapper = "function " + name + "(" + scope + "," + host + "){let codexDictationClient=__codexDictationAppServer_" + name + "(" + scope + "," + host + ");(globalThis.__CODEX_DICTATION_APP_SERVERS__??=new Map).set(" + host + ",codexDictationClient);globalThis.__CODEX_DICTATION_APP_SERVER__=codexDictationClient;return codexDictationClient}\nfunction __codexDictationAppServer_" + name + "(" + scope + "," + host + "){" + body + "}";
                source = source[..modernBridge.Index] + wrapper + source[(bodyEnd + 1)..];
                break;
            }
            modernBridge = modernBridge.NextMatch();
        }
        // 26.1111 把 resolver 改成对象属性形态 `V:function(scope,host){...}`，而且 body 里有多个 return。
        // 包成 IIFE 统一收口，返回值照旧，同时把 client 挂到 window 供注入脚本读取配置。
        var propertyBridge = Regex.Match(source, @"(?<fn>[$A-Za-z_][$\w]*):function\((?<scope>[$A-Za-z_][$\w]*),(?<host>[$A-Za-z_][$\w]*)\)\{let [$A-Za-z_][$\w]*=\{stack:\[\],error:void 0,hasError:!1\};try\{", RegexOptions.CultureInvariant);
        while (propertyBridge.Success)
        {
            var signatureStart = source.IndexOf("function(", propertyBridge.Index, StringComparison.Ordinal);
            var bodyStart = signatureStart < 0 ? -1 : source.IndexOf('{', signatureStart);
            var bodyEnd = bodyStart < 0 ? -1 : FindBlockEnd(source, bodyStart);
            if (bodyEnd > 0)
            {
                var scope = propertyBridge.Groups["scope"].Value;
                var host = propertyBridge.Groups["host"].Value;
                var body = source[(bodyStart + 1)..bodyEnd];
                if (body.Contains(".forHost(", StringComparison.Ordinal))
                {
                    var name = propertyBridge.Groups["fn"].Value;
                    var wrapper = name + ":function(" + scope + "," + host + "){let codexDictationClient=(()=>{" + body + "})();(globalThis.__CODEX_DICTATION_APP_SERVERS__??=new Map).set(" + host + ",codexDictationClient);globalThis.__CODEX_DICTATION_APP_SERVER__=codexDictationClient;return codexDictationClient}";
                    source = source[..propertyBridge.Index] + wrapper + source[(bodyEnd + 1)..];
                    break;
                }
            }
            propertyBridge = propertyBridge.NextMatch();
        }
        // 26.1215: AppServerManager 的客户端出口改成对象属性 forHost:e=>$(e).client。
        source = Regex.Replace(source,
            @"forHost:(?<host>[$A-Za-z_][$\w]*)=>(?<caller>[$A-Za-z_][$\w]*)\(\k<host>\)\.client",
            "forHost:${host}=>{let codexDictationClient=${caller}(${host}).client;(globalThis.__CODEX_DICTATION_APP_SERVERS__??=new Map).set(${host},codexDictationClient);globalThis.__CODEX_DICTATION_APP_SERVER__=codexDictationClient;return codexDictationClient}",
            RegexOptions.CultureInvariant);
        return source;
    }

    private static string PatchContextPanelSource(string source) => PatchAppServerBridge(source);

    // 26.1029 把标题调用改成 `...void 0!==_.serviceName?{...}`，旧的正则不再命中；
    // 这里按括号配对找出整段 generateTitle 调用，再用标题路由包一层。
    private static string PatchTitleRouter(string source)
    {
        var search = 0;
        while (true)
        {
            var marker = source.IndexOf(".threadMetadataGeneration?.generateTitle(", search, StringComparison.Ordinal);
            if (marker < 0) return source;
            var open = source.IndexOf('(', marker);
            var close = open < 0 ? -1 : FindBlockEnd(source, open, '(', ')');
            if (close < 0) return source;
            var args = source[(open + 1)..close];
            if (Regex.IsMatch(args, @"^\{\.\.\.[$A-Za-z_][$\w]*\.request,readOnlyAppToolAllowlist:[$A-Za-z_][$\w]*,prompt:", RegexOptions.CultureInvariant))
            {
                var prefixStart = Math.Max(0, marker - 120);
                var returned = Regex.Match(source[prefixStart..marker], @"return (?<services>[$A-Za-z_][$\w]*\.appServices)$", RegexOptions.CultureInvariant);
                // shortcut: scope lookup is bounded to 6 KB; revisit if the client's title function grows.
                var ready = Regex.Matches(source[Math.Max(0, marker - 6000)..marker],
                    @"(?<ready>[$A-Za-z_][$\w]*)=[$A-Za-z_][$\w]*\.then\(async function\(\{conversationId:(?<id>[$A-Za-z_][$\w]*),cwd:[$A-Za-z_][$\w]*\}\)\{let\[[^\]]+\]=await Promise\.all\(\[(?<store>[$A-Za-z_][$\w]*)\.getCachedConversationMetadata\(\k<id>\),\k<store>\.getHostId\(\)\]\)",
                    RegexOptions.CultureInvariant).Cast<Match>().LastOrDefault();
                if (returned.Success && ready is not null)
                {
                    var start = prefixStart + returned.Groups["services"].Index;
                    var conversationGetter = "()=>" + ready.Groups["ready"].Value + ".then(__codexTitleState=>__codexTitleState?" + ready.Groups["store"].Value + ".getCachedConversationMetadata(__codexTitleState.conversationId):null)";
                    var modernReplacement = "(__codexTitleArgs=>globalThis.__CODEX_TITLE_ROUTER__?.title?.(" + conversationGetter + ",__codexTitleArgs)??" + returned.Groups["services"].Value + ".threadMetadataGeneration?.generateTitle(__codexTitleArgs))(" + args + ")";
                    source = source[..start] + modernReplacement + source[(close + 1)..];
                    search = start + modernReplacement.Length;
                    continue;
                }
            }
            var awaitIndex = source.LastIndexOf("await ", marker, StringComparison.Ordinal);
            if (close < 0 || awaitIndex < 0 || marker - awaitIndex > 120)
            {
                search = marker + 1;
                continue;
            }
            var expressionStart = awaitIndex + "await ".Length;
            var native = source[expressionStart..(close + 1)];
            var prompt = Regex.Match(native, @"prompt:(?<prompt>[\s\S]{1,600}?),(?:maxTitleChars|cwd):", RegexOptions.CultureInvariant);
            var conversation = Regex.Match(native, @"\.\.\.(?:void 0!==)?(?<conversation>[$A-Za-z_][$\w]*)\.serviceName", RegexOptions.CultureInvariant);
            if (!prompt.Success || !conversation.Success)
            {
                search = close + 1;
                continue;
            }
            var replacement = "await (globalThis.__CODEX_TITLE_ROUTER__?.title?.(" + conversation.Groups["conversation"].Value + ",{prompt:" + prompt.Groups["prompt"].Value + "})??" + native + ")";
            source = source[..awaitIndex] + replacement + source[(close + 1)..];
            search = awaitIndex + replacement.Length;
        }
    }

    private static string PatchDictationSource(string source)
    {
        source = PatchAppServerBridge(source);
        const string connectInfoCall = "async function Zfo(){return(await Ax.getInstance().post(`/codex/dictation-stream-connect-info`,void 0)).body}";
        source = source.Replace(connectInfoCall,
            "async function Zfo(){return globalThis.__CODEX_DICTATION_CONNECT_INFO__??(await Ax.getInstance().post(`/codex/dictation-stream-connect-info`,void 0)).body}",
            StringComparison.Ordinal);
        // 26.1029/26.1103：既可能是命名函数，也可能是 Promise.race 里的匿名 async function。
        source = Regex.Replace(source,
            @"async function(?<name> [$A-Za-z_][$\w]*)?\(\)\{return\(await (?<client>[$A-Za-z_][$\w]*(?:\.[$A-Za-z_][$\w]*)*)\.getInstance\(\)\.post\((?<quote>[`""])/codex/dictation-stream-connect-info\k<quote>,void 0\)\)\.body\}",
            "async function${name}(){return globalThis.__CODEX_DICTATION_CONNECT_INFO__??(await ${client}.getInstance().post(\"/codex/dictation-stream-connect-info\",void 0)).body}",
            RegexOptions.CultureInvariant);
        // 26.1215: connect-info 改走生成的 API 客户端，结果解构出 {websocketUrl, protocols}。
        source = Regex.Replace(source,
            @"(?<call>[$A-Za-z_][$\w]*(?:\.[$A-Za-z_][$\w]*)*)\((?<signal>[$A-Za-z_][$\w]*)\.signal\)\.then\(\(\{websocketUrl:(?<ws>[$A-Za-z_][$\w]*),protocols:(?<protocols>[$A-Za-z_][$\w]*)\}\)=>",
            "(globalThis.__CODEX_DICTATION_CONNECT_INFO__?Promise.resolve(globalThis.__CODEX_DICTATION_CONNECT_INFO__):${call}(${signal}.signal)).then(({websocketUrl:${ws},protocols:${protocols}})=>",
            RegexOptions.CultureInvariant);
        source = Regex.Replace(source, @"o\s*=\s*[$A-Za-z_][$\w]*\?\.dictationStreaming\s*,\s*s", "o=null,s", RegexOptions.CultureInvariant);
        // 26.1029 把原生传输换成 appServices?.dictationStreaming；置空才会走我们的 connect-info。
        source = NativeDictationTransportPattern.Replace(source, "${name}=null");
        // Keep the helper's /dictation endpoint when the native v2 transcription rollout is enabled.
        source = Regex.Replace(source,
            @"return this\.options\.useTranscriptionServer&&(?=\([$A-Za-z_][$\w]*\.pathname=new URL\(""v2/stream"")",
            "return !globalThis.__CODEX_DICTATION_CONNECT_INFO__&&this.options.useTranscriptionServer&&",
            RegexOptions.CultureInvariant);
        var authIndex = source.IndexOf(DictationAuthGate, StringComparison.Ordinal);
        if (authIndex >= 0) source = source.Remove(authIndex, DictationAuthGate.Length).Insert(authIndex, "return{isLoading:!1,isError:!1,isCapable:!0}");
        var index = source.IndexOf(DictationCapabilityGate, StringComparison.Ordinal);
        if (index >= 0) source = source.Remove(index, DictationCapabilityGate.Length).Insert(index, "return{isLoading:!1,isError:!1,isCapable:!0}");
        var streaming = "streamingEnabled:n";
        index = source.IndexOf(streaming, StringComparison.Ordinal);
        if (index >= 0) source = source.Remove(index, streaming.Length).Insert(index, "streamingEnabled:!0");
        // 26.1103：composer 的 streaming 开关由功能旗标重算，旧的 streamingEnabled:n 锚点不再命中。
        // 不强制打开会退回官方缓冲转写，helper 根本收不到 WebSocket。
        source = Regex.Replace(source,
            @"(?<prefix>dictationAudio:[^,}]{0,80}appServices\?\.dictationAudio,streamingEnabled:)(?<flag>[$A-Za-z_][$\w]*)",
            "${prefix}!0",
            RegexOptions.CultureInvariant);
        // 同一条 start 路径还有一层 composer rollout 判定；它绕过 streamingEnabled prop。
        // 直接把这个最终布尔量钉成 true，保证仍走我们的 WebSocket。
        source = Regex.Replace(source,
            @"let t=e\$\?\(0,[$A-Za-z_][$\w]*\.[$A-Za-z_][$\w]*\)\([^;]{0,160}\)\?\?[^;]{0,160}:eB;",
            "let t=!0;",
            RegexOptions.CultureInvariant);
        // 26.1111：composer 的流式开关从 streamingEnabled prop 挪到了 193594 里的 feature 判断，
        // 不钉死会退回"录音后整段上传"的旧路径，helper 收不到 WebSocket。
        source = Regex.Replace(source,
            @"let (?<name>[$A-Za-z_][$\w]*)=(?<flag>[$A-Za-z_][$\w]*)\?(?:\(0,)?(?<module>[$A-Za-z_][$\w]*)\.(?<method>[$A-Za-z_][$\w]*)\)?\([^;]{0,200}\)\?\?[^;]{0,200}:(?<fallback>[$A-Za-z_][$\w]*);(?=[\s\S]{0,800}?prepareStreaming\(""composer"")",
            "let ${name}=!0;",
            RegexOptions.CultureInvariant);
        index = source.IndexOf(GlobalDictationCapabilityGate, StringComparison.Ordinal);
        if (index >= 0) source = source.Remove(index, GlobalDictationCapabilityGate.Length).Insert(index, "return{isLoading:!1,isError:!1,isCapable:!0}");
        index = source.IndexOf(GlobalDictationCapabilityGateV2, StringComparison.Ordinal);
        if (index >= 0) source = source.Remove(index, GlobalDictationCapabilityGateV2.Length).Insert(index, "return{isLoading:!1,isError:!1,isCapable:!0}");
        index = source.IndexOf(ChatGptDictationCapabilityGate, StringComparison.Ordinal);
        if (index >= 0) source = source.Remove(index, ChatGptDictationCapabilityGate.Length).Insert(index, "return{isLoading:!1,isError:!1,isCapable:!0}");
        source = source.Replace(DictationFirstPartyGate, DictationFirstPartyUnlocked, StringComparison.Ordinal);
        var keepVisible = "n==null||n.configuredHotkey==null&&n.configuredToggleHotkey==null||s.isPending";
        source = source.Replace(keepVisible, "s.isPending", StringComparison.Ordinal);
        source = Regex.Replace(source, @"n\s*==\s*null\s*\|\|\s*n(?:\?\.)?configuredHotkey\s*==\s*null\s*&&\s*n(?:\?\.)?configuredToggleHotkey\s*==\s*null\s*\|\|\s*s\.isPending", "s.isPending", RegexOptions.CultureInvariant);
        source = Regex.Replace(source,
            @"(?<setter>[$A-Za-z_][$\w]*)\((?:e\.configuredHotkey!=null\|\|e\.configuredToggleHotkey!=null|null!=e\.configuredHotkey\|\|null!=e\.configuredToggleHotkey)\?[`""]idle[`""]:[`""]initializing[`""]\)",
            "${setter}(`idle`)", RegexOptions.CultureInvariant);
        const string keepVisibleMutation = "m=e=>{s.mutate({keepVisible:e})}";
        const string keepVisibleFallback = "m=e=>{let t=G(`global-dictation-hotkey-state`);i.setQueryData(t,{...(n??{}),keepVisible:e});s.mutate({keepVisible:e})}";
        source = source.Replace(keepVisibleMutation, keepVisibleFallback, StringComparison.Ordinal);
        const string composerPattern = @"(?<callback>[$A-Za-z_][$\w]*)=e=>\{if\((?<controller>[$A-Za-z_][$\w]*)\.view\.dom\.isConnected\)\{\k<controller>\.insertDictationText\(e\);return\}(?<fallback>[$A-Za-z_][$\w]*)\((?<scope>[$A-Za-z_][$\w]*),t=>(?<insert>[$A-Za-z_][$\w]*)\(t,e\)\)\},";
        const string composerReplacement = "${callback}=(window.__CODEX_DICTATION_REGISTER_COMPOSER__?.(${controller}),e=>{if(${controller}.view.dom.isConnected){${controller}.insertDictationText(e);return}${fallback}(${scope},t=>${insert}(t,e))}),";
        source = new Regex(composerPattern, RegexOptions.CultureInvariant).Replace(source, composerReplacement);
        source = PatchTitleRouter(source);
        return source;
    }

    private static bool ContainsDictationCapabilityGate(string source) =>
        source.Contains(DictationCapabilityGate, StringComparison.Ordinal) ||
        source.Contains(DictationAuthGate, StringComparison.Ordinal) ||
        source.Contains(GlobalDictationCapabilityGate, StringComparison.Ordinal) ||
        source.Contains(GlobalDictationCapabilityGateV2, StringComparison.Ordinal) ||
        source.Contains(ChatGptDictationCapabilityGate, StringComparison.Ordinal) ||
        source.Contains(DictationFirstPartyGate, StringComparison.Ordinal);

    private static void ValidateDictationCapabilityPatch(string patched)
    {
        if (ContainsDictationCapabilityGate(patched))
            throw new InvalidDataException("Codex dictation capability gate was not patched.");
        if (patched.Contains("!n.disabledForWorkspace", StringComparison.Ordinal))
            throw new InvalidDataException("Codex ChatGPT dictation capability gate was not patched.");
    }

    private static void ValidateAppBundlePatch(string source, string patched)
    {
        if (string.Equals(source, patched, StringComparison.Ordinal))
            throw new InvalidDataException("Codex dictation bundle did not match any known injection point.");
        if (!patched.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal))
            throw new InvalidDataException("Codex dictation connect-info injection point was not patched.");
        if (source.Contains("?.dictationStreaming", StringComparison.Ordinal) && patched.Contains("?.dictationStreaming", StringComparison.Ordinal))
            throw new InvalidDataException("Codex native dictation transport was not disabled.");
        if (source.Contains("streamingEnabled:", StringComparison.Ordinal) && !patched.Contains("streamingEnabled:!0", StringComparison.Ordinal))
            throw new InvalidDataException("Codex streaming dictation capability was not enabled.");
        if (source.Contains("appServices?.dictationAudio,streamingEnabled:", StringComparison.Ordinal) &&
            !patched.Contains("appServices?.dictationAudio,streamingEnabled:!0", StringComparison.Ordinal))
            throw new InvalidDataException("Codex composer streaming dictation capability was not enabled.");
        if (source.Contains("e$?(0,", StringComparison.Ordinal) && !patched.Contains("let t=!0;", StringComparison.Ordinal))
            throw new InvalidDataException("Codex composer streaming dictation rollout gate was not enabled.");
    }

    // 26.915 把输入框（composer）相关代码挪到了 app-primary bundle。注入脚本的预览桥靠
    // window.__CODEX_DICTATION_REGISTER_COMPOSER__ 拿到 ProseMirror controller，注册后它会把
    // insertDictationText 包一层：提交最终文本前先清掉预览区间，否则最后一句会在输入框里出现两遍。
    // 26.1029 起回调改成 return-status 形态，旧锚点不再命中；在回调创建时就把 controller 注册给
    // 注入脚本，才能在流式预览最终落字前清掉预览区间。
    private static readonly Regex ComposerCallbackPattern = new(
        @"(?<callback>[$A-Za-z_][$\w]*)=(?<async>async\s*(?:\([^()]*\)|[$A-Za-z_][$\w]*)=>\{)(?<body>[^{}]{0,400}?)(?<controller>[$A-Za-z_][$\w]*)\.dictation\.finish\(",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    // 主输入框的 controller 在构造时就注册，不用等回调创建，晚加载的 chunk 也能覆盖到。
    private static string RegisterComposerControllers(string source)
    {
        const string anchor = "this.dictation=new ";
        var index = 0;
        while ((index = source.IndexOf(anchor, index, StringComparison.Ordinal)) >= 0)
        {
            var open = source.IndexOf('(', index);
            if (open < 0) break;
            var end = FindBlockEnd(source, open, '(', ')');
            if (end < 0) break;
            const string insert = ";window.__CODEX_DICTATION_REGISTER_COMPOSER__?.(this)";
            source = source.Insert(end + 1, insert);
            index = end + 1 + insert.Length;
        }
        return source;
    }

    private static string RegisterComposerCallbacks(string source)
    {
        var edits = new List<(int Start, int End, string Controller)>();
        foreach (Match match in ComposerCallbackPattern.Matches(source))
        {
            var open = source.IndexOf('{', match.Groups["async"].Index);
            if (open < 0) continue;
            var end = FindBlockEnd(source, open);
            if (end < 0) continue;
            edits.Add((match.Groups["async"].Index, end + 1, match.Groups["controller"].Value));
        }
        for (var index = edits.Count - 1; index >= 0; index--)
        {
            var (start, end, controller) = edits[index];
            source = source.Insert(end, ")").Insert(start, "(window.__CODEX_DICTATION_REGISTER_COMPOSER__?.(" + controller + "),");
        }
        return source;
    }

    private static int FindBlockEnd(string source, int openIndex, char open = '{', char close = '}')
    {
        var depth = 0;
        for (var index = openIndex; index < source.Length; index++)
        {
            var character = source[index];
            if (character is '"' or '\'' or '`')
            {
                for (index++; index < source.Length; index++)
                {
                    if (source[index] == '\\') { index++; continue; }
                    if (source[index] == character) break;
                }
                continue;
            }
            if (character == open) depth++;
            else if (character == close && --depth == 0) return index;
        }
        return -1;
    }

    private static string PatchComposerRegistration(string source)
    {
        source = RegisterComposerControllers(source);
        source = RegisterComposerCallbacks(source);
        source = Regex.Replace(source,
            @"(?<callback>[$A-Za-z_][$\w]*)=async (?<arg>[$A-Za-z_][$\w]*)=>\{(?<holder>[$A-Za-z_][$\w]*)\.current&&!(?<controller>[$A-Za-z_][$\w]*)\.view\.isDestroyed&&await \k<controller>\.dictation\.finish\(\k<arg>\)===`not-active`&&\k<holder>\.current&&!\k<controller>\.view\.isDestroyed&&\k<controller>\.insertDictationText\(\k<arg>\)\}",
            "${callback}=(window.__CODEX_DICTATION_REGISTER_COMPOSER__?.(${controller}),async ${arg}=>{${holder}.current&&!${controller}.view.isDestroyed&&await ${controller}.dictation.finish(${arg})===`not-active`&&${holder}.current&&!${controller}.view.isDestroyed&&${controller}.insertDictationText(${arg})})",
            RegexOptions.CultureInvariant);
        return Regex.Replace(source,
            @"async function (?<function>[$A-Za-z_][$\w]*)\((?<scope>[$A-Za-z_][$\w]*),(?<controller>[$A-Za-z_][$\w]*),(?<text>[$A-Za-z_][$\w]*),(?<append>[$A-Za-z_][$\w]*)\)\{if\(\k<append>\|\|await (?<finish>[$A-Za-z_][$\w]*)\(\k<scope>,\k<controller>,\k<text>\)===`not-active`\)\{",
            "async function ${function}(${scope},${controller},${text},${append}){window.__CODEX_DICTATION_REGISTER_COMPOSER__?.(${controller});if(${append}||await ${finish}(${scope},${controller},${text})===`not-active`){",
            RegexOptions.CultureInvariant);
    }

    private static Task PatchGlobalDictationBundleAndReloadAsync(string websocketUrl, CancellationToken cancellationToken) =>
        RunPatchChildAsync("--patch-global", websocketUrl, cancellationToken);

    private static async Task PatchGlobalDictationBundleAndReloadCoreAsync(string websocketUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(websocketUrl), token);
        await WaitForPageLoadedAsync(socket, TimeSpan.FromSeconds(2), token);
        await SendCdpAsync(socket, 8, "Runtime.enable", new { }, token);
        await WaitForCdpResponseAsync(socket, 8, token);
        var patterns = PatchBundlePatterns();
        if (patterns.Length == 0)
        {
            Log("No patchable bundles were found; global dictation bundle patch skipped.");
            return;
        }
        await SendCdpAsync(socket, 1, "Fetch.enable", new { patterns }, token);
        await WaitForCdpResponseAsync(socket, 1, token);
        await SendCdpAsync(socket, 2, "Page.reload", new { ignoreCache = true }, token);
        var pausedRequests = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                var paused = await ReceiveCdpMessageAsync(socket, 8 * 1024 * 1024, token);
                if (paused?["method"]?.GetValue<string>() != "Fetch.requestPaused") continue;
                var requestId = paused["params"]?["requestId"]?.GetValue<string>();
                if (requestId is null) continue;
                pausedRequests.Add(requestId);
                var url = paused["params"]?["request"]?["url"]?.GetValue<string>() ?? "";
                var source = await ReadPausedBundleAsync(socket, requestId, token);
                var patched = PatchDictationSource(source);
                await FulfillBundleAsync(socket, paused, requestId, patched, token);
                pausedRequests.Remove(requestId);
                Log("Bundle patched: " + BundleName(url) + " (global dictation)");
                break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log("Global dictation bundle patch window expired.");
        }
        finally
        {
            await ReleasePausedRequestsAsync(socket, pausedRequests);
        }
    }

    private static Task SendCdpAsync(ClientWebSocket socket, int id, string method, object parameters, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters }), WebSocketMessageType.Text, true, cancellationToken);


    private static async Task<JsonNode> WaitForCdpResponseAsync(ClientWebSocket socket, int id, CancellationToken cancellationToken)
    {
        while (true)
        {
            var inbox = CdpInboxes.GetOrCreateValue(socket);
            JsonNode? message = null;
            lock (inbox.Messages)
            {
                var queued = inbox.Messages.FirstOrDefault(item => item["id"]?.GetValue<int>() == id);
                if (queued is not null)
                {
                    inbox.Messages = new Queue<JsonNode>(inbox.Messages.Where(item => !ReferenceEquals(item, queued)));
                    message = queued;
                }
            }
            message ??= JsonNode.Parse(await ReceiveTextAsync(socket, 32 * 1024 * 1024, cancellationToken) ?? throw new WebSocketException("CDP closed unexpectedly."));
            if (message!["id"]?.GetValue<int>() != id)
            {
                lock (inbox.Messages) inbox.Messages.Enqueue(message);
                continue;
            }
            if (message["error"] is not null) throw new InvalidOperationException($"CDP command failed: {message["error"]}");
            return message;
        }
    }

    private static async Task<JsonNode> ReceiveCdpMessageAsync(ClientWebSocket socket, int maxBytes, CancellationToken cancellationToken)
    {
        var inbox = CdpInboxes.GetOrCreateValue(socket);
        lock (inbox.Messages)
        {
            if (inbox.Messages.Count > 0) return inbox.Messages.Dequeue();
        }
        var text = await ReceiveTextAsync(socket, maxBytes, cancellationToken, skipOversize: true) ?? throw new WebSocketException("CDP closed unexpectedly.");
        return text.Length == 0 ? SkippedCdpMessage : JsonNode.Parse(text)!;
    }

    private static string LoadInjectionScript(int port, string token)
    {
        var helper = JsonSerializer.Serialize(new { url = $"http://127.0.0.1:{port}{(ContextPanelOnly ? "/context" : "/config")}?token={Uri.EscapeDataString(token)}" });
        var panel = ReadEmbeddedText("CodexDictation.context-panel.js");
        if (ContextPanelOnly) return panel.Replace("__HELPER_CONFIG__", helper, StringComparison.Ordinal);
        var info = JsonSerializer.Serialize(new
        {
            websocketUrl = $"ws://127.0.0.1:{port}/dictation",
            protocols = new[] { "chatgpt-dictation", token, "codex-desktop" }
        });
        return (ReadEmbeddedText("CodexDictation.injection.js") + "\n" + panel)
            .Replace("__CONNECT_INFO__", info, StringComparison.Ordinal)
            .Replace("__HELPER_CONFIG__", helper, StringComparison.Ordinal);
    }

    private static string ReadEmbeddedText(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded script {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static int ActivateCodex(int debugPort)
    {
        var args = $"--remote-debugging-port={debugPort} --remote-allow-origins=http://127.0.0.1:{debugPort} {LocalNetworkOptOut}";
        var manager = (IApplicationActivationManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"))!)!;
        try
        {
            var aumid = ResolvePackageAumid();
            var result = manager.ActivateApplication(aumid, args, 0, out var processId);
            if (result < 0) Marshal.ThrowExceptionForHR(result);
            Log($"Activated {aumid} with CDP port {debugPort} (pid {processId}).");
            return checked((int)processId);
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    // ActivateApplication 是同步 COM 调用：如果 Codex 启动时卡住（例如 Chromium 报 profile 错误对话框），
    // 它会一直阻塞，日志里就只剩 "Helper listening" 而没有任何后续，用户侧表现为"Codex 起不来"。
    // 这里先确保没有残留的 ChatGPT 进程占着 profile，再带超时地激活，卡住就清理并重试一次。
    private static async Task ActivateCodexAsync(int debugPort, IReadOnlyCollection<int> confirmedCodexIds)
    {
        await WaitForCodexProcessesGoneAsync(TimeSpan.FromSeconds(20), confirmedCodexIds);
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Log($"Activating Codex with CDP port {debugPort} (attempt {attempt}).");
            int? launchedProcessId = null;
            var activation = Task.Run(() =>
            {
                try { return (ProcessId: (int?)ActivateCodex(debugPort), Error: (Exception?)null); }
                catch (Exception error) { return (ProcessId: (int?)null, Error: error); }
            });
            var finished = await Task.WhenAny(activation, Task.Delay(TimeSpan.FromSeconds(30)));
            if (finished == activation)
            {
                var result = await activation;
                launchedProcessId = result.ProcessId;
                if (result.Error is null)
                {
                    try
                    {
                        await WaitForCdpEndpointAsync(debugPort, TimeSpan.FromSeconds(20));
                        return;
                    }
                    catch (Exception error)
                    {
                        Log($"Activated Codex did not expose CDP: {error.Message}");
                    }
                }
                else Log($"Activation failed: {result.Error.GetType().Name}: {result.Error.Message}");
            }
            else
            {
                Log("Activation did not return within 30s; Codex appears stuck during startup.");
            }
            if (launchedProcessId is int pid) await CloseCodexProcessAsync(pid);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        throw new InvalidOperationException("Unable to activate Codex.");
    }

    private static async Task WaitForCdpEndpointAsync(int debugPort, TimeSpan timeout)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await http.GetAsync($"http://127.0.0.1:{debugPort}/json/list");
                if (response.IsSuccessStatusCode)
                {
                    _ = JsonNode.Parse(await response.Content.ReadAsStringAsync())?.AsArray()
                        ?? throw new InvalidDataException("CDP target response was empty.");
                    Log($"Codex CDP endpoint ready on port {debugPort}.");
                    return;
                }
                lastError = new HttpRequestException($"HTTP {(int)response.StatusCode} from CDP.");
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                lastError = error;
            }
            await Task.Delay(250);
        }
        throw new TimeoutException($"CDP endpoint was not ready within {timeout.TotalSeconds:0}s ({lastError?.Message ?? "no response"}).");
    }

    private static async Task CloseCodexProcessAsync(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase))
            {
                Log($"Closing failed Codex activation pid {processId} before retry.");
                await CloseExistingCodexAsync([process]);
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static async Task WaitForCodexProcessesGoneAsync(TimeSpan timeout, IReadOnlyCollection<int> killableIds)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (GetCodexProcesses().Length == 0) return;
            var remainingNow = GetCodexProcesses();
            if (remainingNow.All(process => killableIds.Contains(process.Id)))
            {
                Log($"Waiting for {remainingNow.Length} leftover ChatGPT process(es) before activation.");
                await CloseExistingCodexAsync(remainingNow);
                continue;
            }
            await Task.Delay(250);
        }
        if (GetCodexProcesses().Length > 0) Log("ChatGPT processes started outside the confirmation are still running; continuing without killing them.");
    }

    private static string ResolvePackageAumid()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"Get-AppxPackage | Where-Object Name -in @('OpenAI.Codex','OpenAI.CodexBeta','OpenAI.ChatGPT-Desktop') | Select-Object -First 1 -ExpandProperty InstallLocation\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to query the Codex Store package.");
        var location = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit(5000);
        if (string.IsNullOrWhiteSpace(location)) throw new InvalidOperationException("Codex Store package was not found.");
        return ResolveAumidFromFolder(Path.GetFileName(location.TrimEnd(Path.DirectorySeparatorChar)));
    }

    private static string ResolveAumidFromFolder(string folder)
    {
        var marker = folder.IndexOf("__", StringComparison.Ordinal);
        var identityEnd = folder.IndexOf('_');
        if (marker < 0 || identityEnd < 0) throw new InvalidDataException("Codex package identity is invalid.");
        return $"{folder[..identityEnd]}_{folder[(marker + 2)..]}!App";
    }

    private static int FreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Config? LoadConfigOrNull()
    {
        var path = ConfigPath();
        if (!File.Exists(path)) return null;
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), JsonOptions) ?? throw new InvalidDataException("Invalid config.json.");
        config = config with
        {
            Dictionary = config.Dictionary ?? Array.Empty<string>(),
            Provider = NormalizeProvider(config.Provider),
            VolcResourceId = string.IsNullOrWhiteSpace(config.VolcResourceId) ? "volc.seedasr.sauc.duration" : config.VolcResourceId,
            TitleMode = NormalizeTitleMode(config.TitleMode),
            TitleWireApi = NormalizeTitleWireApi(config.TitleWireApi),
            TitleBaseUrl = (config.TitleBaseUrl ?? "").Trim(),
            TitleModel = (config.TitleModel ?? "").Trim()
        };
        if (config.Provider == "aliyun")
        {
            if (config.WorkspaceId.Length > 0) ValidateWorkspaceId(config.WorkspaceId);
        }
        else if (config.Provider == "volcengine") ValidateVolcResourceId(config.VolcResourceId);
        if (config.Language.Length is < 2 or > 8) throw new InvalidDataException("Invalid ASR language.");
        return config;
    }

    private static void SaveConfig(Config config)
    {
        var path = ConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(config, JsonOptions));
    }

    private static string ConfigPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ProductName, "config.json");
    private static bool IsConfigRequestAuthorized(HttpContext context, string token) =>
        string.Equals(context.Request.Query["token"], token, StringComparison.Ordinal);
    private static async Task<string> ReadBodyAsync(HttpContext context, int maxBytes)
    {
        if (context.Request.ContentLength is > 0 && context.Request.ContentLength > maxBytes) throw new InvalidDataException("Request body is too large.");
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        if (Encoding.UTF8.GetByteCount(body) > maxBytes) throw new InvalidDataException("Request body is too large.");
        return body;
    }
    private static void AddCorsHeaders(HttpResponse response)
    {
        var origin = response.HttpContext.Request.Headers.Origin.ToString();
        response.Headers.AccessControlAllowOrigin = string.IsNullOrWhiteSpace(origin) ? "*" : origin;
        response.Headers.Vary = "Origin";
        response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
        response.Headers.AccessControlAllowHeaders = "Content-Type";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        response.Headers["Access-Control-Max-Age"] = "600";
        response.Headers.CacheControl = "no-store";
    }
    private static string NormalizeProvider(string? value) => value?.ToLowerInvariant() switch
    {
        "volcengine" => "volcengine",
        "doubaoime" or "doubao-ime" => "doubaoime",
        _ => "aliyun"
    };
    private static string NormalizeTitleMode(string? value) => value?.ToLowerInvariant() switch
    {
        "custom" => "custom",
        "current" => "current",
        _ => "off"
    };
    private static string NormalizeTitleWireApi(string? value) =>
        string.Equals(value, "responses", StringComparison.OrdinalIgnoreCase) ? "responses" : "chat";

    private static string CredentialTarget(string provider) =>
        provider == "volcengine" ? VolcengineCredentialTarget : AliyunCredentialTarget;

    private static void ValidateWorkspaceId(string? value)
    {
        if (value is null || value.Length is < 8 or > 128 || value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
            throw new ArgumentException("Invalid Aliyun WorkspaceId.");
    }

    private static void ValidateVolcResourceId(string? value)
    {
        if (value is null || value.Length is < 4 or > 128 || value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_')))
            throw new ArgumentException("Invalid Volcengine Resource ID.");
    }

    private static void HideConsole()
    {
        if (OperatingSystem.IsWindows()) ShowWindow(GetConsoleWindow(), 0);
    }

    private static async Task<string> ReadStubRequestAsync(Stream stream)
    {
        var buffer = new byte[65_536];
        var read = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read));
            if (count <= 0) break;
            read += count;
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0) continue;
            var length = 0;
            foreach (var line in text[..headerEnd].Split("\r\n"))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line["Content-Length:".Length..].Trim());
            if (read >= headerEnd + 4 + length) return text;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    internal static void Log(string message)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ProductName);
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "helper.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private static async Task<int> SelfTestAsync()
    {
        var input = Enumerable.Range(0, 4800).Select(i => (short)(Math.Sin(i * 2 * Math.PI * 440 / 48000) * 16000)).ToArray();
        var bytes = new byte[input.Length * 2];
        Buffer.BlockCopy(input, 0, bytes, 0, bytes.Length);
        var resampler = new Pcm16Resampler(48000, 16000);
        var output = resampler.Process(bytes[..3000]).Concat(resampler.Process(bytes[3000..])).ToArray();
        if (output.Length is < 3190 or > 3210) throw new Exception($"Resampler output length is wrong: {output.Length}");
        using var document = JsonDocument.Parse(DictationSession.ClosedEvent("session", 3));
        if (document.RootElement.GetProperty("session").GetProperty("status").GetString() != "closed") throw new Exception("Closed event is invalid.");
        if (ResolveAumidFromFolder("OpenAI.Codex_26.820.9563.0_x64__2p2nqsd0c76g0") != "OpenAI.Codex_2p2nqsd0c76g0!App") throw new Exception("AUMID parsing is invalid.");
        if (!LocalNetworkOptOut.Contains("LocalNetworkAccessChecksWebSockets", StringComparison.Ordinal)) throw new Exception("Local network launch flags are invalid.");
        var gateSource = "async function Zfo(){return(await Ax.getInstance().post(`/codex/dictation-stream-connect-info`,void 0)).body} return{isLoading:a,isError:!1,isCapable:!a&&n&&i===`chatgpt`} streamingEnabled:n return{isLoading:t,isError:!1,isCapable:!t&&(n!=null||i===!1)&&(n!==`chatgpt`||r!==!1)} n==null||n.configuredHotkey==null&&n.configuredToggleHotkey==null||s.isPending m=e=>{s.mutate({keepVisible:e})} ii=e=>{if(lt.view.dom.isConnected){lt.insertDictationText(e);return}pq(W,t=>j0o(t,e))},ai=e=>{}";
        var patchedGate = PatchDictationSource(gateSource);
        var childPatchedGate = await PatchSourceInChildAsync("dictation", gateSource, CancellationToken.None);
        if (!string.Equals(childPatchedGate, patchedGate, StringComparison.Ordinal))
            throw new Exception("Bundle patch helper process round-trip is invalid.");
        if (!patchedGate.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal) || Regex.Matches(patchedGate, "isCapable:!0").Count < 2 || !patchedGate.Contains("streamingEnabled:!0", StringComparison.Ordinal) || patchedGate.Contains("configuredHotkey==null", StringComparison.Ordinal) || !patchedGate.Contains("s.isPending", StringComparison.Ordinal) || !patchedGate.Contains("setQueryData(t", StringComparison.Ordinal) || !patchedGate.Contains("__CODEX_DICTATION_REGISTER_COMPOSER__", StringComparison.Ordinal)) throw new Exception("Dictation gate patch is invalid.");
        var currentBundleSource = "async function lTs(){return(await sS.getInstance().post(`/codex/dictation-stream-connect-info`,void 0)).body} o=qc?.dictationStreaming,s return{isLoading:a,isError:!1,isCapable:!a&&n&&i===`chatgpt`} streamingEnabled:n return{isLoading:t,isError:!1,isCapable:!t&&(n!=null||i===!1)&&(n!==`chatgpt`||r!==!1)} S(e.configuredHotkey!=null||e.configuredToggleHotkey!=null?`idle`:`initializing`)";
        var patchedCurrentBundle = PatchDictationSource(currentBundleSource);
        if (!patchedCurrentBundle.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal) || !patchedCurrentBundle.Contains("o=null,s", StringComparison.Ordinal) || !patchedCurrentBundle.Contains("streamingEnabled:!0", StringComparison.Ordinal) || !patchedCurrentBundle.Contains("S(`idle`)", StringComparison.Ordinal))
            throw new Exception("Current Codex dictation bundle patch is invalid.");
        ValidateAppBundlePatch(currentBundleSource, patchedCurrentBundle);
        var composerStreamingSource = "return{...e,cleanupEnabled:!1,dictationAudio:y.appServices?.dictationAudio,streamingEnabled:i}";
        var patchedComposerStreaming = PatchDictationSource(composerStreamingSource);
        if (!patchedComposerStreaming.Contains("dictationAudio:y.appServices?.dictationAudio,streamingEnabled:!0", StringComparison.Ordinal))
            throw new Exception("Codex composer streaming dictation gate is invalid.");
        var composerStreamingFlagSource = "let t=e$?(0,s._s)(eH,D,x)??eH.get(s.F,null!=a.chatgpt):eB;";
        if (!PatchDictationSource(composerStreamingFlagSource).Contains("let t=!0;", StringComparison.Ordinal))
            throw new Exception("Codex composer streaming rollout gate is invalid.");
        var latestComposerStreamingFlag = "let r=eT?m._(eR,Y,Z)??eR.get(m.F,null!=S.chatgpt):eI;if(r)try{e4.current=j.prepareStreaming(\"composer\",en)";
        if (!PatchDictationSource(latestComposerStreamingFlag).Contains("let r=!0;", StringComparison.Ordinal))
            throw new Exception("Codex 26.1215 composer streaming rollout gate is invalid.");
        var latestConnectSource = "g.O(s.signal).then(({websocketUrl:t,protocols:n})=>new WebSocket(t,n))";
        var patchedLatestConnect = PatchDictationSource(latestConnectSource);
        if (!patchedLatestConnect.Contains("Promise.resolve(globalThis.__CODEX_DICTATION_CONNECT_INFO__)", StringComparison.Ordinal) ||
            !patchedLatestConnect.Contains("websocketUrl:t,protocols:n", StringComparison.Ordinal))
            throw new Exception("Codex 26.1215 dictation connect-info call is invalid.");
        var latestGlobalGateSource = "let y=r.u(c.u,({get:e})=>{let{authLoading:t,authMethod:n,hasChatGptToken:r,requiresAuth:i}=e(l.P);" + GlobalDictationCapabilityGateV2 + "})";
        var patchedLatestGlobalGate = PatchDictationSource(latestGlobalGateSource);
        if (ContainsDictationCapabilityGate(patchedLatestGlobalGate) || !patchedLatestGlobalGate.Contains("return{isLoading:!1,isError:!1,isCapable:!0}", StringComparison.Ordinal))
            throw new Exception("Codex 26.1215 global dictation capability gate is invalid.");
        var latestConfigBridgeSource = "K={forHost:e=>$(e).client,async collectAppStateSnapshot(e,t){}}";
        var patchedLatestConfigBridge = PatchDictationSource(latestConfigBridgeSource);
        if (!patchedLatestConfigBridge.Contains("__CODEX_DICTATION_APP_SERVERS__", StringComparison.Ordinal) ||
            !patchedLatestConfigBridge.Contains(".set(e,codexDictationClient)", StringComparison.Ordinal))
            throw new Exception("Codex 26.1215 config client bridge patch is invalid.");
        var latestOverlaySource = "eS(null!=e.configuredHotkey||null!=e.configuredToggleHotkey?\"idle\":\"initializing\")";
        if (!PatchDictationSource(latestOverlaySource).Contains("eS(`idle`)", StringComparison.Ordinal))
            throw new Exception("Codex 26.1215 dictation overlay state patch is invalid.");
        var chatGptGateSource = "nJt=W(J,({get:e})=>{if(!navigator?.mediaDevices?.getUserMedia||typeof MediaRecorder>`u`)return{isLoading:!1,isError:!1,isCapable:!1};" + ChatGptDictationCapabilityGate + "}) " + DictationFirstPartyGate + "configFeatures:[]}";
        var patchedChatGptGate = PatchDictationSource(chatGptGateSource);
        if (patchedChatGptGate.Contains("!n.disabledForWorkspace", StringComparison.Ordinal) || !patchedChatGptGate.Contains("return{isLoading:!1,isError:!1,isCapable:!0}", StringComparison.Ordinal) || !patchedChatGptGate.Contains(DictationFirstPartyUnlocked, StringComparison.Ordinal))
            throw new Exception("ChatGPT dictation capability patch is invalid.");
        var latestBundleSource = currentBundleSource.Replace("o=qc?.dictationStreaming,s", "o=tl?.dictationStreaming,s", StringComparison.Ordinal);
        var patchedLatestBundle = PatchDictationSource(latestBundleSource);
        ValidateAppBundlePatch(latestBundleSource, patchedLatestBundle);
        if (!patchedLatestBundle.Contains("o=null,s", StringComparison.Ordinal))
            throw new Exception("Codex 26.928 native dictation transport patch is invalid.");
        var relocatedGateSource = "function GU(e,t){let n=e.get(KU);if(n==null)throw Error(`AppServerManager RPC is not connected`);return n.forHost(t)} return{isLoading:a,isError:!1,isCapable:!a&&n&&i===`chatgpt`} return{isLoading:t,isError:!1,isCapable:!t&&(n!=null||i===!1)&&(n!==`chatgpt`||r!==!1)}";
        var patchedRelocatedGate = PatchDictationSource(relocatedGateSource);
        ValidateDictationCapabilityPatch(patchedRelocatedGate);
        if (!patchedRelocatedGate.Contains("__CODEX_DICTATION_APP_SERVERS__", StringComparison.Ordinal) || Regex.Matches(patchedRelocatedGate, "isCapable:!0").Count < 2)
            throw new Exception("Codex 26.924 app-shared dictation patch is invalid.");
        var configBridgeSource = "function Dm(e,t){let n=e.get(Om);if(n==null)throw Error(`AppServerManager RPC is not connected`);return n.forHost(t)}";
        var patchedConfigBridge = PatchDictationSource(configBridgeSource);
        if (!patchedConfigBridge.Contains("__CODEX_DICTATION_APP_SERVERS__", StringComparison.Ordinal) || !patchedConfigBridge.Contains(".set(t,codexDictationClient)", StringComparison.Ordinal) || !patchedConfigBridge.Contains("__CODEX_DICTATION_APP_SERVER__", StringComparison.Ordinal))
            throw new Exception("Codex config client bridge patch is invalid.");
        var deferredConfigBridgeSource = "function Dm(e,t){try{var d=w();let s=e.get(A,t),n=e.get(B);if(n!=null&&s.status!==`disconnected`&&(s.status!==`unavailable`||!e.get(C).includes(t)))try{return n.forHost(t)}catch{}let{client:r}=s;if(r!=null)return r.rpc;return null}finally{d.d()}}";
        var patchedDeferredBridge = PatchContextPanelSource(deferredConfigBridgeSource);
        if (!patchedDeferredBridge.Contains("__CODEX_DICTATION_APP_SERVERS__", StringComparison.Ordinal) || !patchedDeferredBridge.Contains("__CODEX_DICTATION_APP_SERVER__", StringComparison.Ordinal))
            throw new Exception("Codex deferred config bridge patch is invalid.");
        using (var started = JsonDocument.Parse(DictationSession.StartedEvent("session", 1)))
        {
            var streamConfig = started.RootElement.GetProperty("session").GetProperty("config");
            if (streamConfig.GetProperty("transcript_delivery_mode").GetString() != "segment" ||
                streamConfig.GetProperty("session_asset_mode").GetString() != "none")
                throw new Exception("Streaming transcript or recording asset mode is invalid.");
        }
        var activationManager = (IApplicationActivationManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"))!)!;
        Marshal.ReleaseComObject(activationManager);
        var injection = LoadInjectionScript(12345, "codex-dictation.test");
        if (injection.Contains("__CONNECT_INFO__", StringComparison.Ordinal) || injection.Contains("__HELPER_CONFIG__", StringComparison.Ordinal) ||
            !injection.Contains(ContextPanelOnly ? "http://127.0.0.1:12345/context" : "http://127.0.0.1:12345/config", StringComparison.Ordinal))
            throw new Exception("Injection script substitution failed.");
        if (!ContextPanelOnly && !injection.Contains("ws://127.0.0.1:12345/dictation", StringComparison.Ordinal))
            throw new Exception("Dictation bridge is missing from the full build.");
        if (!ContextPanelOnly && (!injection.Contains("value=\"doubaoime\"", StringComparison.Ordinal) || !injection.Contains("data-doubao-note", StringComparison.Ordinal)))
            throw new Exception("Doubao IME settings are missing from the full build.");
        if (!ContextPanelOnly && (!injection.Contains("insertText(next", StringComparison.Ordinal) || !injection.Contains("clearPreview", StringComparison.Ordinal) || !injection.Contains("lastFocusedComposer", StringComparison.Ordinal) || !injection.Contains("aria-modal", StringComparison.Ordinal)))
            throw new Exception("Native dictation preview bridge is missing.");
        ContextPanel.SelfTest();
        if (!injection.Contains("__codexContextPanelReceive", StringComparison.Ordinal) || !injection.Contains("codex-context-panel", StringComparison.Ordinal))
            throw new Exception("Context panel script is missing.");
        if (ContextPanelOnly && (injection.Contains("Dictation ASR", StringComparison.Ordinal) || injection.Contains("__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal)))
            throw new Exception("Context panel build contains Voice features.");
        var volcJson = DictationSession.BuildVolcJsonFrame(Encoding.UTF8.GetBytes("{}"), 1);
        if (!volcJson.AsSpan(0, 4).SequenceEqual(new byte[] { 0x11, 0x11, 0x11, 0x00 }) || !Encoding.UTF8.GetString(DictationSession.Gunzip(volcJson[12..])).Equals("{}", StringComparison.Ordinal))
            throw new Exception("Volcengine JSON frame is invalid.");
        var volcAudio = DictationSession.BuildVolcAudioFrame(new byte[] { 1, 2, 3, 4 }, -1, true);
        if (!volcAudio.AsSpan(0, 4).SequenceEqual(new byte[] { 0x11, 0x23, 0x01, 0x00 }) || BinaryPrimitives.ReadInt32BigEndian(volcAudio.AsSpan(4, 4)) != -1 || !DictationSession.Gunzip(volcAudio[12..]).SequenceEqual(new byte[] { 1, 2, 3, 4 }))
            throw new Exception("Volcengine audio frame is invalid.");
        // 空收尾包：显式不压缩、不发 gzip 头（避免依赖 GZipStream 对空输入的运行时行为）。
        var volcEnd = DictationSession.BuildVolcAudioFrame(Array.Empty<byte>(), -2, true);
        if (!volcEnd.AsSpan(0, 4).SequenceEqual(new byte[] { 0x11, 0x23, 0x00, 0x00 }) || BinaryPrimitives.ReadInt32BigEndian(volcEnd.AsSpan(4, 4)) != -2 || volcEnd.Length != 12)
            throw new Exception("Volcengine end frame is invalid.");
        // 响应帧头：8 字节（无 sequence）/ 12 字节（含 sequence）/ type 15 错误帧（固定 12 字节头）。
        var frame8 = new byte[] { 0x11, 0x90, 0x10, 0x00, 0, 0, 0, 2, (byte)'{', (byte)'}' };
        var parsed8 = DictationSession.ParseVolcFrame(frame8);
        if (parsed8.Type != 9 || parsed8.Sequence != 0 || Encoding.UTF8.GetString(parsed8.Payload) != "{}")
            throw new Exception("Volcengine 8-byte header frame is invalid.");
        var frame12 = new byte[] { 0x11, 0x91, 0x10, 0x00, 0, 0, 0, 7, 0, 0, 0, 2, (byte)'{', (byte)'}' };
        var parsed12 = DictationSession.ParseVolcFrame(frame12);
        if (parsed12.Type != 9 || parsed12.Sequence != 7 || Encoding.UTF8.GetString(parsed12.Payload) != "{}")
            throw new Exception("Volcengine 12-byte header frame is invalid.");
        var errorMessage = Encoding.UTF8.GetBytes("{\"error\":\"boom\"}");
        var errorFrame = new byte[12 + errorMessage.Length];
        errorFrame[0] = 0x11; errorFrame[1] = 0xF0; errorFrame[2] = 0x00; errorFrame[3] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(errorFrame.AsSpan(4, 4), 45023239);
        BinaryPrimitives.WriteUInt32BigEndian(errorFrame.AsSpan(8, 4), (uint)errorMessage.Length);
        errorMessage.CopyTo(errorFrame, 12);
        var parsedError = DictationSession.ParseVolcFrame(errorFrame);
        if (parsedError.Type != 15 || Encoding.UTF8.GetString(parsedError.Payload) != "{\"error\":\"boom\"}")
            throw new Exception("Volcengine error frame is invalid.");
        // 错误文案提取：字符串形态 / 嵌套对象 / code+message，且任何形态都不许抛异常。
        foreach (var (json, expected) in new[]
        {
            ("{\"error\":\"boom\"}", "boom"),
            ("{\"error\":{\"message\":\"nested boom\"}}", "nested boom"),
            ("{\"code\":400,\"message\":\"code boom\"}", "code boom"),
            ("{\"error\":123}", "Volcengine ASR error."),
            ("\"just a string\"", "Volcengine ASR error.")
        })
        {
            using var errorDocument = JsonDocument.Parse(json);
            var actual = DictationSession.VolcError(errorDocument.RootElement);
            if (actual != expected) throw new Exception($"Volcengine error message extraction is invalid: {json} -> {actual}");
        }
        // 26.1029 锚点：connect-info 换双引号、dictation 门比 authMethod、composer 回调换 return-status 形态。
        var chatGptConnect = "async function c(){return(await d._n.getInstance().post(\"/codex/dictation-stream-connect-info\",void 0)).body}";
        if (!PatchDictationSource(chatGptConnect).Contains("globalThis.__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal))
            throw new Exception("ChatGPT connect-info injection point was not patched.");
        var anonymousConnect = "async function(){return(await d._n.getInstance().post(\"/codex/dictation-stream-connect-info\",void 0)).body}";
        if (!PatchDictationSource(anonymousConnect).Contains("globalThis.__CODEX_DICTATION_CONNECT_INFO__", StringComparison.Ordinal))
            throw new Exception("Anonymous connect-info injection point was not patched.");
        var automationTitleSource = "let n=ez.appServices.threadMetadataGeneration?.generateTitle({hostId:eK.fI,prompt:(0,eF.f)(e),cwd:null,readOnlyAppToolAllowlist:[]})";
        ValidateBundlePatch(automationTitleSource, PatchDictationSource(automationTitleSource));
        var authGateFixture = "Y=(0,r.un)(c.u,({get:e})=>{let t=e(p.dx),n=e(p.JW),{authLoading:r,authMethod:i}=e(l.PO),a=r||t;return{isLoading:a,isError:!1,isCapable:!a&&n&&\"chatgpt\"===i}})";
        if (PatchDictationSource(authGateFixture).Contains("isCapable:!a&&n", StringComparison.Ordinal))
            throw new Exception("Dictation auth gate was not patched.");
        var modernComposer = "let p;e1[2]!==r?(n=async e=>{if(!h.current||r.view.isDestroyed)return!1;let t=await r.dictation.finish(e);return\"cancelled\"!==t&&(!0),!0},e1[2]=r):n=e1[3];";
        if (!PatchComposerRegistration(modernComposer).Contains("__CODEX_DICTATION_REGISTER_COMPOSER__?.(r)", StringComparison.Ordinal))
            throw new Exception("Modern composer callback was not registered.");
        var controllerFixture = "class C{constructor(e){this.view=e,this.dictation=new E.Ip(e,()=>this.isInputActive)}insertDictationText(e){}}";
        if (!PatchComposerRegistration(controllerFixture).Contains("__CODEX_DICTATION_REGISTER_COMPOSER__?.(this)", StringComparison.Ordinal))
            throw new Exception("Composer controller registration is invalid.");
        var archiveDirectory = Directory.CreateTempSubdirectory("codex-dictation-asar-").FullName;
        var asarPath = Path.Combine(archiveDirectory, "app.asar");
        var webviewPath = Path.Combine(archiveDirectory, "webview.asar");
        try
        {
            if (FindFrontendArchive(archiveDirectory) is not null) throw new Exception("Missing archive was not detected.");
            var payload = Encoding.UTF8.GetBytes("prepareStreaming(\"composer\");" + new string(' ', 25_000));
            var headerJson = "{\"files\":{\"webview\":{\"files\":{\"assets\":{\"files\":{\"123.abc.js\":{\"size\":" + payload.Length + ",\"offset\":\"0\"}}}}}}}";
            while (Encoding.UTF8.GetByteCount(headerJson) % 4 != 1) headerJson += " ";
            var headerBytes = Encoding.UTF8.GetBytes(headerJson);
            var padding = new byte[3];
            using (var stream = File.Create(asarPath))
            {
                var prefix = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(0, 4), 4);
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(4, 4), (uint)(headerBytes.Length + padding.Length + 8));
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(8, 4), (uint)(headerBytes.Length + padding.Length + 4));
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(12, 4), (uint)headerBytes.Length);
                stream.Write(prefix);
                stream.Write(headerBytes);
                stream.Write(padding);
                stream.Write(payload);
            }
            if (ScanAppBundles(asarPath) is not ["123.abc.js"]) throw new Exception("asar bundle discovery is invalid.");
            if (FindFrontendArchive(archiveDirectory) != asarPath) throw new Exception("Legacy frontend archive was not selected.");
            File.Copy(asarPath, webviewPath);
            if (FindFrontendArchive(archiveDirectory) != webviewPath || ScanAppBundles(webviewPath) is not ["123.abc.js"])
                throw new Exception("Split frontend archive discovery is invalid.");
        }
        finally
        {
            File.Delete(asarPath);
            File.Delete(webviewPath);
            Directory.Delete(archiveDirectory);
        }
        // composer 锚点漂移防护：用最小的合成片段断言两个锚点都能被替换。
        var composerFixture = "let p;t[0]===r?p=t[1]:(p=async e=>{l.current&&!r.view.isDestroyed&&await r.dictation.finish(e)===`not-active`&&l.current&&!r.view.isDestroyed&&r.insertDictationText(e)},t[0]=r,t[1]=p);async function HWe(e,t,n,r){if(r||await VWe(e,t,n)===`not-active`){if(t.view.dom.isConnected){r?t.appendText(n):t.insertDictationText(n);return}}}";
        if (Regex.Matches(PatchComposerRegistration(composerFixture), @"__CODEX_DICTATION_REGISTER_COMPOSER__\?\.").Count != 2)
            throw new Exception("Composer registration anchors did not match the fixture.");
        var titleBundleSource = "async function dXn(){let o=t.getConversation(n);let a=await yU.threadMetadataGeneration?.generateTitle({hostId:t.getHostId(),prompt:yYn(u),cwd:i,readOnlyAppToolAllowlist:r,...o.serviceName===void 0?{}:{serviceName:o.serviceName}}),s=a?.title.trim();return s}";
        var patchedTitleBundle = PatchDictationSource(titleBundleSource);
        if (!patchedTitleBundle.Contains("__CODEX_TITLE_ROUTER__", StringComparison.Ordinal) ||
            !patchedTitleBundle.Contains("prompt:yYn(u)", StringComparison.Ordinal) ||
            !patchedTitleBundle.Contains("threadMetadataGeneration?.generateTitle(", StringComparison.Ordinal))
            throw new Exception("Title router bundle patch is invalid.");
        var currentTitleBundleSource = "async function dXn(){let o=t.getConversation(n),s=t.getHostId(),a=await Oi.threadMetadataGeneration?.generateTitle({hostId:s,prompt:Lqn(d,a),maxTitleChars:a,cwd:i,readOnlyAppToolAllowlist:r,...o.serviceName===void 0?{}:{serviceName:o.serviceName}}),c=a?.title.trim();return c}";
        var currentPatchedTitleBundle = PatchDictationSource(currentTitleBundleSource);
        if (!currentPatchedTitleBundle.Contains("__CODEX_TITLE_ROUTER__", StringComparison.Ordinal) ||
            !currentPatchedTitleBundle.Contains("prompt:Lqn(d,a)", StringComparison.Ordinal) ||
            !currentPatchedTitleBundle.Contains("threadMetadataGeneration?.generateTitle(", StringComparison.Ordinal))
            throw new Exception("Current title router bundle patch is invalid.");
        var extractedTitle = TitleGenerator.Extract("```json\n{\"title\":\"  Add  title  router \",\"description\":\"route titles\"}\n```");
        if (extractedTitle?.Title != "Add title router" || extractedTitle.Description != "route titles")
            throw new Exception("Title response parsing is invalid.");
        var labeledTitle = TitleGenerator.Extract("title: 迁移 C 盘 .codex 文件夹 description: 将 .codex 从 C 盘迁移到 D 盘");
        if (labeledTitle?.Title != "迁移 C 盘 .codex 文件夹" || labeledTitle.Description != "将 .codex 从 C 盘迁移到 D 盘")
            throw new Exception("Labeled title response parsing is invalid.");
        var uppercaseLabeledTitle = TitleGenerator.Extract("Title: 排查 vibe-usage 静默运行失效 Description: 定位静默运行失败原因");
        if (uppercaseLabeledTitle?.Title != "排查 vibe-usage 静默运行失效" || uppercaseLabeledTitle.Description != "定位静默运行失败原因")
            throw new Exception("Uppercase labeled title response parsing is invalid.");
        var multilineLabeledTitle = TitleGenerator.Extract("**Title:** Fix title labels\n**Description:** Remove extra labels");
        if (multilineLabeledTitle?.Title != "Fix title labels" || multilineLabeledTitle.Description != "Remove extra labels")
            throw new Exception("Multiline labeled title response parsing is invalid.");
        if (TitleGenerator.Extract("**Codex Title**") is not { Title: "Codex Title" })
            throw new Exception("Markdown title cleanup is invalid.");
        if (TitleGenerator.Extract(new string('x', 40)) is not { Title.Length: 36 }) throw new Exception("Title truncation is invalid.");
        if (TitleGenerator.Endpoint("https://example.com/v1", "chat") != "https://example.com/v1/chat/completions" ||
            TitleGenerator.Endpoint("https://example.com", "responses") != "https://example.com/responses" ||
            TitleGenerator.Endpoint("https://generativelanguage.googleapis.com/v1beta/openai", "chat") != "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")
            throw new Exception("Title endpoint building is invalid.");
        var codexConfig = CodexConfigFile.Parse("model = \"deepseek-v4-flash\"\nmodel_catalog_json = \"cc-switch-model-catalog.json\"\nmodel_provider = \"Relay\"\n[model_providers.Relay]\nname = \"Relay\"\nbase_url = \"https://example.com/v1\"\nwire_api = \"responses\"\nexperimental_bearer_token = \"sk-test\"\n");
        var relayProvider = codexConfig.FindProvider(codexConfig.ModelProvider);
        if (codexConfig.Model != "deepseek-v4-flash" || codexConfig.ModelCatalog != "cc-switch-model-catalog.json" || relayProvider?.BaseUrl != "https://example.com/v1" || relayProvider.Token != "sk-test" || relayProvider.WireApi != "responses")
            throw new Exception("Codex config parsing is invalid.");
        if (CodexConfigFile.LowestEffortOf(new[] { "low", "high", "max" }) != "low" ||
            CodexConfigFile.LowestEffortOf(new[] { "medium", "none", "high" }) != "none" ||
            CodexConfigFile.LowestEffortOf(Array.Empty<string>()) != "minimal")
            throw new Exception("Reasoning effort selection is invalid.");
        var catalogPath = Path.Combine(Path.GetTempPath(), $"codex-dictation-catalog-{Guid.NewGuid():N}.json");
        File.WriteAllText(catalogPath, "{\"models\":[{\"slug\":\"stub-model\",\"supported_reasoning_levels\":[{\"effort\":\"high\"},{\"effort\":\"low\"},{\"effort\":\"max\"}]}]}");
        try
        {
            var catalogConfig = CodexConfigFile.Parse($"model = \"stub-model\"\nmodel_catalog_json = \"{catalogPath.Replace("\\", "/")}\"\n");
            if (catalogConfig.LowestEffort(null) != "low" || catalogConfig.LowestEffort("missing-model") != "minimal")
                throw new Exception("Model catalog lookup is invalid.");
        }
        finally { File.Delete(catalogPath); }
        using var stub = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        stub.Start();
        var stubPort = ((IPEndPoint)stub.LocalEndpoint).Port;
        var stubRequests = new List<string>();
        var stubServer = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var client = await stub.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var request = await ReadStubRequestAsync(stream);
                stubRequests.Add(request);
                var stripped = !request.Contains("response_format", StringComparison.Ordinal) && !request.Contains("reasoning_effort", StringComparison.Ordinal);
                var success = attempt > 0 && stripped;
                var payload = success
                    ? "{\"choices\":[{\"message\":{\"content\":\"{\\\"title\\\":\\\"Route titles\\\",\\\"description\\\":\\\"through the stub\\\"}\"}}]}"
                    : "{\"error\":{\"message\":\"invalid schema: reasoning_effort and response_format\"}}";
                var body = Encoding.UTF8.GetBytes(payload);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(success ? 200 : 400)} {(success ? "OK" : "Bad Request")}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(body);
            }
        });
        var stubConfig = new Config("ws-12345678", "zh", Array.Empty<string>(), "aliyun", "volc.seedasr.sauc.duration",
            "custom", $"http://127.0.0.1:{stubPort}", "gpt-4o-mini", "chat");
        var generatedTitle = await TitleGenerator.GenerateAsync(stubConfig, "generate a title", null, null, CancellationToken.None);
        await stubServer.WaitAsync(TimeSpan.FromSeconds(15));
        stub.Stop();
        if (generatedTitle?.Title != "Route titles" || generatedTitle.Description != "through the stub")
            throw new Exception("Title round-trip is invalid.");
        if (stubRequests.Count != 2 || !stubRequests[0].Contains("response_format", StringComparison.Ordinal) || !stubRequests[0].Contains("reasoning_effort", StringComparison.Ordinal) ||
            stubRequests[1].Contains("response_format", StringComparison.Ordinal) || stubRequests[1].Contains("reasoning_effort", StringComparison.Ordinal) || !stubRequests[1].Contains("gpt-4o-mini", StringComparison.Ordinal))
            throw new Exception("Title retry payload is invalid.");
        var doubaoRequest = DoubaoImeProtocol.EncodeRequest("token", "ASR", "StartTask", null, null, "req-1", DoubaoImeProtocol.FrameState.Unspecified);
        var doubaoRequestFields = DoubaoImeProtocol.DecodeFields(doubaoRequest);
        if (Encoding.UTF8.GetString((byte[])doubaoRequestFields[3]) != "ASR" ||
            Encoding.UTF8.GetString((byte[])doubaoRequestFields[5]) != "StartTask" ||
            Encoding.UTF8.GetString((byte[])doubaoRequestFields[8]) != "req-1" ||
            (ulong)doubaoRequestFields[9] != 0)
            throw new Exception("Doubao IME request encoding is invalid.");
        var doubaoResponse = PbString(4, "SessionStarted").Concat(PbVarint(5, 0)).Concat(PbString(7, "{\"results\":[]}")).ToArray();
        var doubaoDecoded = DoubaoImeProtocol.DecodeResponse(doubaoResponse);
        if (doubaoDecoded.MessageType != "SessionStarted" || doubaoDecoded.StatusCode != 0 || doubaoDecoded.ResultJson != "{\"results\":[]}")
            throw new Exception("Doubao IME response decoding is invalid.");
        var opusInput = new byte[640];
        for (var index = 0; index < 320; index++)
        {
            var sample = (short)(Math.Sin(index * 2 * Math.PI * 440 / 16000) * 8000);
            opusInput[index * 2] = (byte)sample;
            opusInput[index * 2 + 1] = (byte)(sample >> 8);
        }
        var opusFrame = new DoubaoImeAudioEncoder().Encode(opusInput);
        if (opusFrame.Length is < 1 or > 1275) throw new Exception("Doubao IME Opus encoder is invalid.");
        if (NormalizeProvider("doubao-ime") != "doubaoime" || NormalizeProvider("doubaoime") != "doubaoime")
            throw new Exception("Doubao IME provider normalization is invalid.");
        Console.WriteLine("Self-test passed.");
        return 0;

        static byte[] PbString(int field, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var result = new List<byte>();
            WriteVarint(result, (ulong)((field << 3) | 2));
            WriteVarint(result, (ulong)bytes.Length);
            result.AddRange(bytes);
            return result.ToArray();
        }

        static byte[] PbVarint(int field, ulong value)
        {
            var result = new List<byte>();
            WriteVarint(result, (ulong)(field << 3));
            WriteVarint(result, value);
            return result.ToArray();
        }

        static void WriteVarint(List<byte> target, ulong value)
        {
            while (value >= 0x80)
            {
                target.Add((byte)(value | 0x80));
                value >>= 7;
            }
            target.Add((byte)value);
        }
    }

    internal sealed record Config(string WorkspaceId, string Language, string[] Dictionary, string Provider = "aliyun", string VolcResourceId = "volc.seedasr.sauc.duration",
        string TitleMode = "off", string TitleBaseUrl = "", string TitleModel = "", string TitleWireApi = "chat", bool ContextPanelEnabled = true);
    private sealed record ConfigRequest(string? WorkspaceId, string? ApiKey, string[]? Dictionary, string? Provider, string? VolcResourceId,
        string? TitleMode = null, string? TitleBaseUrl = null, string? TitleModel = null, string? TitleWireApi = null, string? TitleApiKey = null,
        bool? ContextPanel = null);
    private sealed record TitleRequest(string? Prompt, string? Model, string? Provider);

    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
        [PreserveSig] int ActivateForFile(IntPtr appUserModelId, IntPtr itemArray, IntPtr verb, out uint processId);
        [PreserveSig] int ActivateForProtocol(IntPtr appUserModelId, IntPtr itemArray, out uint processId);
    }

    internal static async Task<string?> ReceiveTextAsync(WebSocket socket, int maxBytes, CancellationToken cancellationToken, bool skipOversize = false)
    {
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var oversize = false;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Only text WebSocket messages are supported.");
            if (!oversize)
            {
                data.Write(buffer, 0, result.Count);
                if (data.Length > maxBytes)
                {
                    if (!skipOversize) throw new InvalidDataException("WebSocket message is too large.");
                    // 超大事件（例如把整个 bundle 打进 console）只丢掉，不能打断注入流程。
                    oversize = true;
                    data.SetLength(0);
                }
            }
            if (result.EndOfMessage) return oversize ? string.Empty : Encoding.UTF8.GetString(data.GetBuffer(), 0, checked((int)data.Length));
        }
    }
}

internal sealed class DictationSession(WebSocket client, Program.Config config, string? apiKey)
{
    private const int MaxClientMessageBytes = 6 * 1024 * 1024;
    private readonly SemaphoreSlim _clientSendLock = new(1, 1);
    private int _sequence;
    private int _transcriptRevision;
    private string _lastPreview = "";
    private string _sessionId = Guid.NewGuid().ToString("N");
    // 火山 auto-assign（X-Api-Sequence: -1）模式下，完整请求占用序号 1，音频从 2 开始累加，
    // 最后一包用下一个序号的负数；从 0 开始会被服务端判为 autoAssignedSequence 不匹配。
    private int _volcSequence = 1;
    // 发出结束包后，服务端回完最后结果就会主动关连接，这属于正常收尾，不能当错误。
    private bool _volcFinalPacketSent;
    private int _volcUtterance;
    private string? _volcUtteranceId;
    private string _volcLastText = "";
    private int _doubaoUtterance;
    private string? _doubaoUtteranceId;
    private string _doubaoLastText = "";
    private bool _doubaoFinishRequested;
    private int _doubaoFrameIndex;
    private int _doubaoClosed;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var startText = await Program.ReceiveTextAsync(client, MaxClientMessageBytes, linked.Token) ?? throw new InvalidDataException("Missing session.start.");
            using var start = JsonDocument.Parse(startText);
            var root = start.RootElement;
            if (root.GetProperty("type").GetString() != "session.start") throw new InvalidDataException("First event must be session.start.");
            var inputRate = root.GetProperty("config").GetProperty("sample_rate_hz").GetInt32();
            if (inputRate is < 8000 or > 192000) throw new InvalidDataException("Unsupported input sample rate.");
            if (root.GetProperty("config").GetProperty("input_audio_format").GetString() != "pcm16") throw new InvalidDataException("Only PCM16 audio is supported.");
            if (root.GetProperty("config").GetProperty("num_channels").GetInt32() != 1) throw new InvalidDataException("Only mono audio is supported.");

            Program.Log($"Dictation session.start received; rate={inputRate}, provider={config.Provider}.");

            if (config.Provider == "doubaoime") await RunDoubaoImeAsync(inputRate, linked);
            else if (config.Provider == "volcengine") await RunVolcengineAsync(inputRate, linked, apiKey ?? throw new InvalidOperationException("ASR API key is missing."));
            else await RunAliyunAsync(inputRate, linked, apiKey ?? throw new InvalidOperationException("ASR API key is missing."));
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Program.Log($"Dictation session error: {error.Message}");
            await TrySendClientErrorAsync(error.Message, cancellationToken);
        }
        finally
        {
            linked.Cancel();
            if (client.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None);
        }
    }

    private async Task RunAliyunAsync(int inputRate, CancellationTokenSource linked, string apiKey)
    {
        using var upstream = new ClientWebSocket();
        upstream.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        upstream.Options.SetRequestHeader("OpenAI-Beta", "realtime=v1");
        var uri = new Uri($"wss://{config.WorkspaceId}.cn-beijing.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3-asr-flash-realtime");
        await upstream.ConnectAsync(uri, linked.Token);
        Program.Log("Aliyun upstream connected.");
        await SendJsonAsync(upstream, new { event_id = EventId(), type = "session.update", session = new
        {
            modalities = new[] { "text" }, input_audio_format = "pcm", sample_rate = 16000,
            input_audio_transcription = new { language = config.Language, corpus = config.Dictionary.Length == 0 ? null : new { text = string.Join("、", config.Dictionary) } },
            turn_detection = new { type = "server_vad", threshold = 0.0, silence_duration_ms = 500 }
        } }, linked.Token);
        await WaitForUpstreamReadyAsync(upstream, linked.Token);
        await SendClientAsync(StartedEvent(_sessionId, NextSequence()), linked.Token);
        var resampler = new Pcm16Resampler(inputRate, 16000);
        var audioChunks = 0;
        var upstreamEvents = RelayUpstreamAsync(upstream, linked.Token);
        while (true)
        {
            var text = await ReceiveClientMessageAsync(linked.Token);
            if (text is null) break;
            using var message = JsonDocument.Parse(text);
            var type = message.RootElement.GetProperty("type").GetString();
            if (type == "audio.append")
            {
                var audio = Convert.FromBase64String(message.RootElement.GetProperty("audio").GetString() ?? "");
                if (audio.Length > 4 * 1024 * 1024 || (audio.Length & 1) != 0) throw new InvalidDataException("Invalid PCM16 audio chunk.");
                var converted = resampler.Process(audio);
                if (converted.Length > 0) { audioChunks++; await SendJsonAsync(upstream, new { event_id = EventId(), type = "input_audio_buffer.append", audio = Convert.ToBase64String(converted) }, linked.Token); }
            }
            else if (type == "session.close")
            {
                await SendJsonAsync(upstream, new { event_id = EventId(), type = "session.finish" }, linked.Token);
                using var finishTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token); finishTimeout.CancelAfter(TimeSpan.FromSeconds(7));
                await upstreamEvents.WaitAsync(finishTimeout.Token); return;
            }
            else throw new InvalidDataException($"Unsupported client event: {type}");
        }
        linked.Cancel(); await IgnoreCancellation(upstreamEvents);
        Program.Log($"Aliyun session ended; audioChunks={audioChunks}.");
    }

    private async Task RunVolcengineAsync(int inputRate, CancellationTokenSource linked, string apiKey)
    {
        using var upstream = new ClientWebSocket();
        var requestId = Guid.NewGuid().ToString();
        upstream.Options.SetRequestHeader("X-Api-Key", apiKey);
        upstream.Options.SetRequestHeader("X-Api-Resource-Id", config.VolcResourceId);
        upstream.Options.SetRequestHeader("X-Api-Request-Id", requestId);
        upstream.Options.SetRequestHeader("X-Api-Connect-Id", Guid.NewGuid().ToString());
        upstream.Options.SetRequestHeader("X-Api-Sequence", "-1");
        await upstream.ConnectAsync(new Uri("wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async"), linked.Token);
        Program.Log("Volcengine upstream connected.");
        await SendVolcFullRequestAsync(upstream, linked.Token);
        await SendClientAsync(StartedEvent(_sessionId, NextSequence()), linked.Token);
        var resampler = new Pcm16Resampler(inputRate, 16000);
        var upstreamEvents = RelayVolcengineAsync(upstream, linked.Token);
        while (true)
        {
            var text = await ReceiveClientMessageAsync(linked.Token);
            if (text is null) break;
            using var message = JsonDocument.Parse(text);
            var type = message.RootElement.GetProperty("type").GetString();
            if (type == "audio.append")
            {
                var audio = Convert.FromBase64String(message.RootElement.GetProperty("audio").GetString() ?? "");
                if (audio.Length > 4 * 1024 * 1024 || (audio.Length & 1) != 0) throw new InvalidDataException("Invalid PCM16 audio chunk.");
                var converted = resampler.Process(audio);
                if (converted.Length > 0) await SendVolcAudioAsync(upstream, converted, false, linked.Token);
            }
            else if (type == "session.close")
            {
                await SendVolcAudioAsync(upstream, Array.Empty<byte>(), true, linked.Token);
                using var finishTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token); finishTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                await upstreamEvents.WaitAsync(finishTimeout.Token); return;
            }
            else throw new InvalidDataException($"Unsupported client event: {type}");
        }
        linked.Cancel(); await IgnoreCancellation(upstreamEvents);
    }

    private async Task RunDoubaoImeAsync(int inputRate, CancellationTokenSource linked)
    {
        var credentials = await DoubaoImeCredentials.GetAsync(linked.Token);
        var requestId = Guid.NewGuid().ToString();
        var sessionConfig = JsonSerializer.Serialize(new
        {
            audio_info = new { channel = 1, format = "speech_opus", sample_rate = 16000 },
            enable_punctuation = true,
            enable_speech_rejection = false,
            extra = new
            {
                app_name = "com.android.chrome",
                cell_compress_rate = 8,
                did = credentials.DeviceId,
                enable_asr_threepass = true,
                enable_asr_twopass = true,
                input_mode = "tool"
            }
        });
        using var upstream = await ConnectDoubaoImeAsync(credentials, requestId, sessionConfig, linked.Token);
        await SendClientAsync(StartedEvent(_sessionId, NextSequence()), linked.Token);
        var resampler = new Pcm16Resampler(inputRate, 16000);
        var frameBuffer = new DoubaoImeFrameBuffer();
        var opus = new DoubaoImeAudioEncoder();
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var audioChunks = 0;
        var upstreamEvents = RelayDoubaoImeAsync(upstream, linked.Token);
        while (true)
        {
            var text = await ReceiveClientMessageAsync(linked.Token);
            if (text is null) break;
            using var message = JsonDocument.Parse(text);
            var type = message.RootElement.GetProperty("type").GetString();
            if (type == "audio.append")
            {
                var pcm = Convert.FromBase64String(message.RootElement.GetProperty("audio").GetString() ?? "");
                if (pcm.Length > 4 * 1024 * 1024 || (pcm.Length & 1) != 0) throw new InvalidDataException("Invalid PCM16 audio chunk.");
                var converted = resampler.Process(pcm);
                if (converted.Length == 0) continue;
                audioChunks++;
                foreach (var frame in frameBuffer.Append(converted))
                    await SendDoubaoAudioAsync(upstream, opus, frame, false, startedAt, requestId, linked.Token);
            }
            else if (type is "session.close" or "session.cancel")
            {
                _doubaoFinishRequested = true;
                var last = frameBuffer.Flush() ?? new byte[640];
                await SendDoubaoAudioAsync(upstream, opus, last, true, startedAt, requestId, linked.Token);
                await SendDoubaoRequestAsync(upstream, credentials.Token, "FinishSession", null, null, requestId, DoubaoImeProtocol.FrameState.Unspecified, linked.Token);
                using var finishTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                finishTimeout.CancelAfter(TimeSpan.FromSeconds(4));
                try { await upstreamEvents.WaitAsync(finishTimeout.Token); }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                {
                    Program.Log("Doubao IME finish timed out; closing session.");
                    await SendDoubaoClosedAsync(linked.Token);
                }
                return;
            }
            else throw new InvalidDataException($"Unsupported client event: {type}");
        }
        linked.Cancel();
        await IgnoreCancellation(upstreamEvents);
        Program.Log($"Doubao IME session ended; audioChunks={audioChunks}.");
    }

    // Retry only explicit quota rejections during the handshake.
    private async Task<ClientWebSocket> ConnectDoubaoImeAsync(DoubaoImeCredentials credentials, string requestId, string sessionConfig, CancellationToken cancellationToken)
    {
        var uri = new Uri("wss://frontier-audio-ime-ws.doubao.com/ocean/api/v1/ws?aid=401734&device_id=" + Uri.EscapeDataString(credentials.DeviceId));
        for (var attempt = 1; ; attempt++)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("User-Agent", DoubaoImeCredentials.UserAgent);
            socket.Options.SetRequestHeader("proto-version", "v2");
            socket.Options.SetRequestHeader("x-custom-keepalive", "true");
            try
            {
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await socket.ConnectAsync(uri, connectTimeout.Token);
                }
                await SendDoubaoRequestAsync(socket, credentials.Token, "StartTask", null, null, requestId, DoubaoImeProtocol.FrameState.Unspecified, cancellationToken);
                await WaitForDoubaoMessageAsync(socket, "TaskStarted", cancellationToken);
                await SendDoubaoRequestAsync(socket, credentials.Token, "StartSession", sessionConfig, null, requestId, DoubaoImeProtocol.FrameState.Unspecified, cancellationToken);
                await WaitForDoubaoMessageAsync(socket, "SessionStarted", cancellationToken);
                Program.Log("Doubao IME upstream connected.");
                return socket;
            }
            catch (Exception error) when (attempt < 4 && error.Message.Contains("concurrency quota", StringComparison.OrdinalIgnoreCase))
            {
                socket.Dispose();
                Program.Log($"Doubao IME quota busy; retrying ({attempt}/3).");
                await Task.Delay(TimeSpan.FromMilliseconds(600 * attempt), cancellationToken);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private static Task SendDoubaoRequestAsync(ClientWebSocket upstream, string token, string method, string? payload, byte[]? audio, string requestId, DoubaoImeProtocol.FrameState state, CancellationToken cancellationToken) =>
        upstream.SendAsync(DoubaoImeProtocol.EncodeRequest(token, "ASR", method, payload, audio, requestId, state), WebSocketMessageType.Binary, true, cancellationToken);

    private async Task SendDoubaoAudioAsync(ClientWebSocket upstream, DoubaoImeAudioEncoder opus, byte[] frame, bool last, long startedAt, string requestId, CancellationToken cancellationToken)
    {
        var state = last ? DoubaoImeProtocol.FrameState.Last : _doubaoFrameIndex == 0 ? DoubaoImeProtocol.FrameState.First : DoubaoImeProtocol.FrameState.Middle;
        var encoded = opus.Encode(frame);
        var payload = JsonSerializer.Serialize(new { extra = new { }, timestamp_ms = startedAt + _doubaoFrameIndex * 20L });
        _doubaoFrameIndex++;
        await upstream.SendAsync(DoubaoImeProtocol.EncodeRequest(null, "ASR", "TaskRequest", payload, encoded, requestId, state), WebSocketMessageType.Binary, true, cancellationToken);
    }

    private async Task WaitForDoubaoMessageAsync(ClientWebSocket upstream, string expected, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        while (true)
        {
            var bytes = await ReceiveDoubaoBinaryAsync(upstream, 4 * 1024 * 1024, timeout.Token);
            if (bytes is null) throw new WebSocketException($"Doubao IME closed before {expected}.");
            var response = DoubaoImeProtocol.DecodeResponse(bytes);
            if (response.MessageType is "TaskFailed" or "SessionFailed")
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(response.StatusMessage) ? $"Doubao IME {expected} failed." : response.StatusMessage);
            if (response.MessageType == expected) return;
        }
    }

    private async Task RelayDoubaoImeAsync(ClientWebSocket upstream, CancellationToken cancellationToken)
    {
        while (true)
        {
            var bytes = await ReceiveDoubaoBinaryAsync(upstream, 8 * 1024 * 1024, cancellationToken);
            if (bytes is null)
            {
                if (_doubaoFinishRequested) { await SendDoubaoClosedAsync(cancellationToken); return; }
                throw new WebSocketException("Doubao IME closed unexpectedly.");
            }
            var response = DoubaoImeProtocol.DecodeResponse(bytes);
            if (response.MessageType is "TaskFailed" or "SessionFailed")
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(response.StatusMessage) ? "Doubao IME ASR failed." : response.StatusMessage);
            if (response.MessageType == "SessionFinished")
            {
                await SendDoubaoClosedAsync(cancellationToken);
                return;
            }
            if (response.ResultJson.Length > 0) await HandleDoubaoResultAsync(response.ResultJson, cancellationToken);
        }
    }

    private async Task HandleDoubaoResultAsync(string json, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return;
        var text = "";
        var isInterim = true;
        var vadFinished = false;
        var nonstream = false;
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(textValue.GetString())) text = textValue.GetString()!;
            if (item.TryGetProperty("is_interim", out var interimValue) && interimValue.ValueKind is JsonValueKind.True or JsonValueKind.False) isInterim = interimValue.GetBoolean();
            if (item.TryGetProperty("is_vad_finished", out var vadValue) && vadValue.ValueKind == JsonValueKind.True) vadFinished = vadValue.GetBoolean();
            if (item.TryGetProperty("extra", out var extraValue) && extraValue.ValueKind == JsonValueKind.Object && extraValue.TryGetProperty("nonstream_result", out var nonstreamValue) && nonstreamValue.ValueKind == JsonValueKind.True) nonstream = nonstreamValue.GetBoolean();
        }
        if (text.Length == 0) return;
        if (nonstream || (!isInterim && vadFinished))
        {
            var firstUtterance = _doubaoUtteranceId is null;
            _doubaoUtteranceId ??= $"doubao-utterance-{++_doubaoUtterance}";
            if (firstUtterance)
                await SendClientAsync(JsonSerializer.Serialize(new { type = "speech.started", sequence_no = NextSequence(), utterance_id = _doubaoUtteranceId }), cancellationToken);
            await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.final", sequence_no = NextSequence(), utterance_id = _doubaoUtteranceId, revision = ++_transcriptRevision, text }), cancellationToken);
            await SendClientAsync(JsonSerializer.Serialize(new { type = "speech.stopped", sequence_no = NextSequence(), utterance_id = _doubaoUtteranceId }), cancellationToken);
            _doubaoUtteranceId = null;
            _doubaoLastText = "";
            _transcriptRevision = 0;
            return;
        }
        if (string.Equals(text, _doubaoLastText, StringComparison.Ordinal)) return;
        var first = _doubaoUtteranceId is null;
        _doubaoUtteranceId ??= $"doubao-utterance-{++_doubaoUtterance}";
        if (first || _transcriptRevision == 0)
            await SendClientAsync(JsonSerializer.Serialize(new { type = "speech.started", sequence_no = NextSequence(), utterance_id = _doubaoUtteranceId }), cancellationToken);
        _doubaoLastText = text;
        await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.segment", sequence_no = NextSequence(), utterance_id = _doubaoUtteranceId, revision = ++_transcriptRevision, text }), cancellationToken);
    }

    private async Task SendDoubaoClosedAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _doubaoClosed, 1) != 0) return;
        await SendClientAsync(ClosedEvent(_sessionId, NextSequence()), cancellationToken);
    }

    private static async Task<byte[]?> ReceiveDoubaoBinaryAsync(WebSocket socket, int maxBytes, CancellationToken cancellationToken)
    {
        using var data = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Doubao IME returned a non-binary frame.");
            data.Write(buffer, 0, result.Count);
            if (data.Length > maxBytes) throw new InvalidDataException("Doubao IME frame is too large.");
            if (result.EndOfMessage) return data.ToArray();
        }
    }

    private async Task SendVolcFullRequestAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var language = config.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : config.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : config.Language;
        var request = new
        {
            user = new { uid = "codex-dictation" },
            audio = new { format = "pcm", codec = "raw", rate = 16000, bits = 16, channel = 1, language },
            request = new
            {
                model_name = "bigmodel", enable_nonstream = true, enable_itn = true, enable_punc = true,
                enable_ddc = true, result_type = "full", show_utterances = true, enable_accelerate_text = false,
                accelerate_score = 0, end_window_size = 800,
                corpus = config.Dictionary.Length == 0 ? null : new { context = JsonSerializer.Serialize(new { hotwords = config.Dictionary.Select(word => new { word }).ToArray() }) }
            }
        };
        await socket.SendAsync(BuildVolcJsonFrame(JsonSerializer.SerializeToUtf8Bytes(request), 1), WebSocketMessageType.Binary, true, cancellationToken);
    }

    private async Task SendVolcAudioAsync(ClientWebSocket socket, byte[] audio, bool last, CancellationToken cancellationToken)
    {
        var sequence = ++_volcSequence;
        if (last) sequence = -sequence;
        if (last) _volcFinalPacketSent = true;
        await socket.SendAsync(BuildVolcAudioFrame(audio, sequence, last), WebSocketMessageType.Binary, true, cancellationToken);
    }

    private async Task RelayVolcengineAsync(ClientWebSocket upstream, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await ReceiveBinaryAsync(upstream, 8 * 1024 * 1024, cancellationToken);
            if (frame is null)
            {
                if (_volcFinalPacketSent)
                {
                    await SendClientAsync(ClosedEvent(_sessionId, NextSequence()), cancellationToken);
                    return;
                }
                throw new WebSocketException("Volcengine closed unexpectedly.");
            }
            if (frame.Value.Type == 15) throw new InvalidOperationException(VolcError(frame.Value.Payload));
            if (frame.Value.Type != 9) continue;
            using var document = JsonDocument.Parse(frame.Value.Payload);
            var root = document.RootElement;
            if (root.TryGetProperty("code", out var code) && code.GetInt32() != 0) throw new InvalidOperationException(VolcError(root));
            if (!root.TryGetProperty("result", out var result))
            {
                if (IsVolcEnd(frame.Value))
                {
                    await SendClientAsync(ClosedEvent(_sessionId, NextSequence()), cancellationToken);
                    return;
                }
                continue;
            }
            var text = result.TryGetProperty("text", out var textValue) ? textValue.GetString() ?? "" : "";
            var definite = false;
            if (result.TryGetProperty("utterances", out var utterances) && utterances.ValueKind == JsonValueKind.Array && utterances.GetArrayLength() > 0)
            {
                // 只认最后一段（当前正在说的那句）：历史分句的 definite 会一直为 true，
                // 而 result.text 是整场累积文本（多句时会重复），只有 utterances 的最后一段
                // 才是当前这句。已有分句由前面的 transcript.final 提交过，不要重复发送。
                var lastUtterance = utterances[utterances.GetArrayLength() - 1];
                if (lastUtterance.TryGetProperty("text", out var utteranceText) && utteranceText.GetString() is { Length: > 0 } value) text = value;
                definite = lastUtterance.TryGetProperty("definite", out var finalValue) && finalValue.GetBoolean();
            }
            if (text.Length > 0)
            {
                _volcUtteranceId ??= $"volc-utterance-{++_volcUtterance}";
                if (_volcLastText.Length == 0) await SendClientAsync(JsonSerializer.Serialize(new { type = "speech.started", sequence_no = NextSequence(), utterance_id = _volcUtteranceId }), cancellationToken);
                if (!string.Equals(text, _volcLastText, StringComparison.Ordinal))
                {
                    _volcLastText = text;
                    await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.segment", sequence_no = NextSequence(), utterance_id = _volcUtteranceId, revision = ++_transcriptRevision, text }), cancellationToken);
                }
                if (definite || IsVolcEnd(frame.Value))
                {
                    await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.final", sequence_no = NextSequence(), utterance_id = _volcUtteranceId, revision = ++_transcriptRevision, text }), cancellationToken);
                    await SendClientAsync(JsonSerializer.Serialize(new { type = "speech.stopped", sequence_no = NextSequence(), utterance_id = _volcUtteranceId }), cancellationToken);
                    Program.Log($"Dictation utterance finalized: {_volcUtteranceId} ({text.Length} chars).");
                    _volcUtteranceId = null; _volcLastText = ""; _transcriptRevision = 0;
                }
            }
            if (IsVolcEnd(frame.Value))
            {
                await SendClientAsync(ClosedEvent(_sessionId, NextSequence()), cancellationToken);
                return;
            }
        }
    }

    internal readonly record struct VolcFrame(int Type, int Sequence, byte[] Payload, int Flags = 0);

    // 末包有两种表达：带 sequence 时用负数序号（flags bit1 = 1，实测服务端用的是这个），
    // 不带 sequence 时只有 flags bit1（此时序号解析为 0），两者都要认。
    private static bool IsVolcEnd(VolcFrame frame) => frame.Sequence < 0 || (frame.Flags & 0x02) != 0;

    internal static byte[] BuildVolcJsonFrame(byte[] json, int sequence) => BuildVolcFrame(0x11, sequence, Gzip(json));
    // 空收尾包不压缩：GZipStream 对空输入的行为跟运行时有关（net8 出 20 字节合法 gzip 流，
    // net10 出 0 字节），与其依赖运行时，不如明确发"无压缩的空 payload"。
    internal static byte[] BuildVolcAudioFrame(byte[] pcm, int sequence, bool last) => BuildVolcFrame(last ? (byte)0x23 : (byte)0x21, sequence, pcm.Length == 0 ? pcm : Gzip(pcm), false);
    private static byte[] BuildVolcFrame(byte flags, int sequence, byte[] payload, bool json = true)
    {
        var frame = new byte[12 + payload.Length];
        // 结束包（payload 为空）不能声明 gzip：.NET 对空输入产出的 gzip 流长度为 0，
        // 服务端会报 "unable to ungzip payload: EOF" 并断开连接。
        frame[0] = 0x11; frame[1] = flags; frame[2] = (byte)((json ? 1 : 0) << 4 | (payload.Length > 0 ? 1 : 0)); frame[3] = 0;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), (uint)payload.Length);
        payload.CopyTo(frame, 12);
        return frame;
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
        return output.ToArray();
    }

    private static async Task<VolcFrame?> ReceiveBinaryAsync(WebSocket socket, int maxBytes, CancellationToken cancellationToken)
    {
        using var data = new MemoryStream(); var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Volcengine returned a non-binary frame.");
            data.Write(buffer, 0, result.Count);
            if (data.Length > maxBytes) throw new InvalidDataException("Volcengine frame is too large.");
            if (!result.EndOfMessage) continue;
            return ParseVolcFrame(data.ToArray());
        }
    }

    // 服务端帧的头部长度由 byte[1] 低 4 位的 flag 决定：带 sequence 时 12 字节，不带时 8 字节
    // （会话开始的首帧就是 8 字节头，硬编码 12 会把 JSON 正文当成长度读）。
    // 错误帧（type 15）是例外：协议上固定 header(4) + error code(4) + error size(4) + message，
    // flags 低位为 0，因此同样按 12 字节读，否则会把 error code 当成 payload 长度，
    // 真正的错误信息就会被 "Invalid Volcengine payload length" 盖掉。
    internal static VolcFrame ParseVolcFrame(byte[] bytes)
    {
        if (bytes.Length < 8 || bytes[0] != 0x11) throw new InvalidDataException("Invalid Volcengine frame header.");
        var messageFlags = bytes[1] & 0x0F;
        var type = bytes[1] >> 4;
        var headerSize = type == 15 || (messageFlags & 0x01) != 0 ? 12 : 8;
        if (bytes.Length < headerSize) throw new InvalidDataException("Invalid Volcengine frame header.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(headerSize - 4, 4));
        if (length > bytes.Length - headerSize)
        {
            // 头部长度判断错了就回退到另一种长度，避免因为协议差异整条会话直接失败。
            var fallback = headerSize == 12 ? 8 : 12;
            if (bytes.Length >= fallback)
            {
                var fallbackLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(fallback - 4, 4));
                if (fallbackLength <= bytes.Length - fallback) { headerSize = fallback; length = fallbackLength; }
            }
            if (length > bytes.Length - headerSize) throw new InvalidDataException("Invalid Volcengine payload length.");
        }
        var sequence = headerSize == 12 ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(4, 4)) : 0;
        var payload = bytes.AsSpan(headerSize, (int)length).ToArray();
        if ((bytes[2] & 0x0F) == 1 && payload.Length > 0) payload = Gunzip(payload);
        return new VolcFrame(type, sequence, payload, messageFlags);
    }

    internal static byte[] Gunzip(byte[] bytes)
    {
        using var input = new MemoryStream(bytes); using var gzip = new GZipStream(input, CompressionMode.Decompress); using var output = new MemoryStream();
        gzip.CopyTo(output); return output.ToArray();
    }

    private const string VolcErrorFallback = "Volcengine ASR error.";

    private static string VolcError(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return VolcError(document.RootElement);
        }
        catch { return VolcErrorFallback; }
    }

    // 服务端的错误形态不止一种：{"error":"decode ws request failed: ..."}（字符串）、
    // {"error":{"message":"..."}}（嵌套对象）、{"code":<非0>,"message":"..."}。
    // 这里必须一次判断到位并且绝不抛异常：TryGetProperty 作用在非对象元素上会抛
    // InvalidOperationException，旧实现把真实原因吞成通用文案（用户只看到 "Volcengine ASR error."）。
    internal static string VolcError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? VolcErrorFallback;
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.String)
                    return nested.GetString() ?? VolcErrorFallback;
            }
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return message.GetString() ?? VolcErrorFallback;
        }
        return VolcErrorFallback;
    }

    private async Task WaitForUpstreamReadyAsync(ClientWebSocket upstream, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        while (true)
        {
            var text = await Program.ReceiveTextAsync(upstream, 1_000_000, timeout.Token) ?? throw new WebSocketException("Aliyun closed before session.updated.");
            using var message = JsonDocument.Parse(text);
            var type = message.RootElement.GetProperty("type").GetString();
            if (type == "session.updated")
            {
                _sessionId = message.RootElement.GetProperty("session").GetProperty("id").GetString() ?? _sessionId;
                return;
            }
            if (type == "error") throw new InvalidOperationException(UpstreamError(message.RootElement));
        }
    }

    private async Task RelayUpstreamAsync(ClientWebSocket upstream, CancellationToken cancellationToken)
    {
        while (true)
        {
            var text = await Program.ReceiveTextAsync(upstream, 1_000_000, cancellationToken);
            if (text is null) throw new WebSocketException("Aliyun closed unexpectedly.");
            using var message = JsonDocument.Parse(text);
            var root = message.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "input_audio_buffer.speech_started" || type == "input_audio_buffer.speech_stopped")
            {
                var utteranceId = root.GetProperty("item_id").GetString() ?? EventId();
                if (type.EndsWith("started", StringComparison.Ordinal))
                {
                    _transcriptRevision = 0;
                    _lastPreview = "";
                }
                var mapped = type.EndsWith("started", StringComparison.Ordinal) ? "speech.started" : "speech.stopped";
                await SendClientAsync(JsonSerializer.Serialize(new { type = mapped, sequence_no = NextSequence(), utterance_id = utteranceId }), cancellationToken);
            }
            else if (type == "conversation.item.input_audio_transcription.text")
            {
                var utteranceId = root.GetProperty("item_id").GetString() ?? EventId();
                var preview = (root.GetProperty("text").GetString() ?? "") + (root.GetProperty("stash").GetString() ?? "");
                if (preview.Length == 0 || preview == _lastPreview) continue;
                _lastPreview = preview;
                await SendClientAsync(JsonSerializer.Serialize(new
                {
                    type = "transcript.segment",
                    sequence_no = NextSequence(),
                    utterance_id = utteranceId,
                    revision = ++_transcriptRevision,
                    text = preview
                }), cancellationToken);
            }
            else if (type == "conversation.item.input_audio_transcription.completed")
            {
                var utteranceId = root.GetProperty("item_id").GetString() ?? EventId();
                var finalText = root.GetProperty("transcript").GetString() ?? "";
                await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.final", sequence_no = NextSequence(), utterance_id = utteranceId, revision = ++_transcriptRevision, text = finalText }), cancellationToken);
            }
            else if (type == "conversation.item.input_audio_transcription.failed")
            {
                await SendClientAsync(JsonSerializer.Serialize(new { type = "transcript.failed", sequence_no = NextSequence(), utterance_id = root.GetProperty("item_id").GetString(), error = ErrorObject(UpstreamError(root)) }), cancellationToken);
            }
            else if (type == "error") throw new InvalidOperationException(UpstreamError(root));
            else if (type == "session.finished")
            {
                await SendClientAsync(ClosedEvent(_sessionId, NextSequence()), cancellationToken);
                if (upstream.State == WebSocketState.Open) await upstream.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "finished", cancellationToken);
                return;
            }
        }
    }

    private async Task SendClientAsync(string json, CancellationToken cancellationToken)
    {
        await _clientSendLock.WaitAsync(cancellationToken);
        try { await client.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken); }
        finally { _clientSendLock.Release(); }
    }

    private async Task<string?> ReceiveClientMessageAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await Program.ReceiveTextAsync(client, MaxClientMessageBytes, timeout.Token);
    }

    private async Task TrySendClientErrorAsync(string message, CancellationToken cancellationToken)
    {
        try
        {
            if (client.State == WebSocketState.Open)
                await SendClientAsync(JsonSerializer.Serialize(new { type = "session.error", sequence_no = NextSequence(), fatal = true, error = ErrorObject(message) }), cancellationToken);
        }
        catch { }
    }

    private static Task SendJsonAsync(ClientWebSocket socket, object value, CancellationToken cancellationToken) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text, true, cancellationToken);

    private static object ErrorObject(string message) => new { code = "asr_error", message, retryable = false };
    private static string EventId() => "event_" + Guid.NewGuid().ToString("N");
    private int NextSequence() => Interlocked.Increment(ref _sequence);
    private static string UpstreamError(JsonElement root) => root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message) ? message.GetString() ?? "Aliyun ASR error." : "Aliyun ASR error.";
    private static async Task IgnoreCancellation(Task task) { try { await task; } catch (OperationCanceledException) { } }

    internal static string StartedEvent(string sessionId, int sequence) => JsonSerializer.Serialize(new
    {
        type = "session.started",
        sequence_no = sequence,
        session = new { session_id = sessionId, status = "active", config = new { provider_mode = "streaming_sse", transcript_delivery_mode = "segment", session_asset_mode = "none" } }
    });

    internal static string ClosedEvent(string sessionId, int sequence) => JsonSerializer.Serialize(new
    {
        type = "session.updated",
        sequence_no = sequence,
        session = new { session_id = sessionId, status = "closed", config = new { provider_mode = "streaming_sse", transcript_delivery_mode = "segment", session_asset_mode = "none" } }
    });
}

internal sealed class Pcm16Resampler(int inputRate, int outputRate)
{
    private readonly double _step = (double)inputRate / outputRate;
    private long _inputIndex = -1;
    private double _nextOutputPosition;
    private short _previous;

    public byte[] Process(byte[] pcm16)
    {
        if ((pcm16.Length & 1) != 0) throw new ArgumentException("PCM16 data must contain complete samples.");
        if (inputRate == outputRate) return pcm16;
        var output = new List<short>((int)Math.Ceiling(pcm16.Length / 2.0 * outputRate / inputRate) + 2);
        for (var offset = 0; offset < pcm16.Length; offset += 2)
        {
            var current = (short)(pcm16[offset] | pcm16[offset + 1] << 8);
            _inputIndex++;
            if (_inputIndex == 0)
            {
                output.Add(current);
                _nextOutputPosition = _step;
            }
            else
            {
                while (_nextOutputPosition <= _inputIndex)
                {
                    var fraction = _nextOutputPosition - (_inputIndex - 1);
                    output.Add((short)Math.Clamp(Math.Round(_previous + fraction * (current - _previous)), short.MinValue, short.MaxValue));
                    _nextOutputPosition += _step;
                }
            }
            _previous = current;
        }
        var bytes = new byte[output.Count * 2];
        for (var i = 0; i < output.Count; i++)
        {
            bytes[i * 2] = (byte)output[i];
            bytes[i * 2 + 1] = (byte)(output[i] >> 8);
        }
        return bytes;
    }
}

internal static class DoubaoImeProtocol
{
    internal enum FrameState
    {
        Unspecified = 0,
        First = 1,
        Middle = 3,
        Last = 9
    }

    internal sealed record Response(string RequestId, string TaskId, string ServiceName, string MessageType, int StatusCode, string StatusMessage, string ResultJson);

    internal static byte[] EncodeRequest(string? token, string serviceName, string methodName, string? payload, byte[]? audio, string requestId, FrameState state)
    {
        using var stream = new MemoryStream();
        if (!string.IsNullOrEmpty(token)) WriteString(stream, 2, token);
        WriteString(stream, 3, serviceName);
        WriteString(stream, 5, methodName);
        if (!string.IsNullOrEmpty(payload)) WriteString(stream, 6, payload);
        if (audio is { Length: > 0 }) WriteBytes(stream, 7, audio);
        WriteString(stream, 8, requestId);
        WriteVarintField(stream, 9, (ulong)state);
        return stream.ToArray();
    }

    internal static Response DecodeResponse(byte[] data)
    {
        var fields = DecodeFields(data);
        return new Response(
            FieldString(fields, 1),
            FieldString(fields, 2),
            FieldString(fields, 3),
            FieldString(fields, 4),
            FieldInt(fields, 5),
            FieldString(fields, 6),
            FieldString(fields, 7));
    }

    internal static Dictionary<int, object> DecodeFields(byte[] data)
    {
        var fields = new Dictionary<int, object>();
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var field = checked((int)(tag >> 3));
            var wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    fields[field] = ReadVarint(data, ref offset);
                    break;
                case 1:
                    offset = checked(offset + 8);
                    break;
                case 2:
                    var length = checked((int)ReadVarint(data, ref offset));
                    if (length < 0 || offset + length > data.Length) throw new InvalidDataException("Invalid Doubao IME protobuf payload.");
                    fields[field] = data.AsSpan(offset, length).ToArray();
                    offset += length;
                    break;
                case 5:
                    offset = checked(offset + 4);
                    break;
                default:
                    throw new InvalidDataException("Unsupported Doubao IME protobuf wire type.");
            }
        }
        return fields;
    }

    private static string FieldString(Dictionary<int, object> fields, int field) =>
        fields.TryGetValue(field, out var value) && value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : "";

    private static int FieldInt(Dictionary<int, object> fields, int field) =>
        fields.TryGetValue(field, out var value) && value is ulong number ? checked((int)number) : 0;

    private static void WriteString(Stream stream, int field, string value) => WriteBytes(stream, field, Encoding.UTF8.GetBytes(value));

    private static void WriteBytes(Stream stream, int field, byte[] value)
    {
        WriteVarint(stream, (ulong)((field << 3) | 2));
        WriteVarint(stream, (ulong)value.Length);
        stream.Write(value);
    }

    private static void WriteVarintField(Stream stream, int field, ulong value)
    {
        WriteVarint(stream, (ulong)(field << 3));
        WriteVarint(stream, value);
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private static ulong ReadVarint(byte[] data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (offset >= data.Length || shift >= 64) throw new InvalidDataException("Invalid Doubao IME protobuf varint.");
            var value = data[offset++];
            result |= (ulong)(value & 0x7F) << shift;
            if ((value & 0x80) == 0) return result;
            shift += 7;
        }
    }
}

internal sealed class DoubaoImeCredentials
{
    internal const string UserAgent = "com.bytedance.android.doubaoime/100102018 (Linux; U; Android 16; en_US; Pixel 7 Pro; Build/BP2A.250605.031.A2; Cronet/TTNetVersion:94cf429a 2025-11-17 QuicVersion:1f89f732 2025-05-08)";
    private const int Aid = 401734;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static string CachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexDictation", "doubao-ime.json");

    public string DeviceId { get; set; } = "";
    public string InstallId { get; set; } = "";
    public string Cdid { get; set; } = "";
    public string OpenUdid { get; set; } = "";
    public string ClientUdid { get; set; } = "";
    public string Token { get; set; } = "";

    internal static async Task<DoubaoImeCredentials> GetAsync(CancellationToken cancellationToken)
    {
        var cached = Load();
        if (cached is not null && cached.DeviceId.Length > 0 && cached.Token.Length > 0 && !IsJwtExpired(cached.Token)) return cached;
        if (cached is not null && cached.DeviceId.Length > 0)
        {
            cached.Token = await FetchTokenAsync(cached.DeviceId, cached.Cdid, cancellationToken);
            Save(cached);
            return cached;
        }
        var fresh = await RegisterAsync(cancellationToken);
        fresh.Token = await FetchTokenAsync(fresh.DeviceId, fresh.Cdid, cancellationToken);
        Save(fresh);
        return fresh;
    }

    private static DoubaoImeCredentials? Load()
    {
        try
        {
            return File.Exists(CachePath) ? JsonSerializer.Deserialize<DoubaoImeCredentials>(File.ReadAllText(CachePath)) : null;
        }
        catch { return null; }
    }

    private static void Save(DoubaoImeCredentials credentials)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        File.WriteAllText(CachePath, JsonSerializer.Serialize(credentials, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<DoubaoImeCredentials> RegisterAsync(CancellationToken cancellationToken)
    {
        var cdid = Guid.NewGuid().ToString();
        var openudid = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var clientudid = Guid.NewGuid().ToString();
        var query = new Dictionary<string, string>
        {
            ["device_platform"] = "android",
            ["os"] = "android",
            ["ssmix"] = "a",
            ["_rticket"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["cdid"] = cdid,
            ["channel"] = "official",
            ["aid"] = Aid.ToString(CultureInfo.InvariantCulture),
            ["app_name"] = "oime",
            ["version_code"] = "100102018",
            ["version_name"] = "1.1.2",
            ["manifest_version_code"] = "100102018",
            ["update_version_code"] = "100102018",
            ["resolution"] = "1080*2400",
            ["dpi"] = "420",
            ["device_type"] = "Pixel 7 Pro",
            ["device_brand"] = "google",
            ["language"] = "zh",
            ["os_api"] = "34",
            ["os_version"] = "16",
            ["ac"] = "wifi"
        };
        var header = new Dictionary<string, object>
        {
            ["device_id"] = 0,
            ["install_id"] = 0,
            ["aid"] = Aid,
            ["app_name"] = "oime",
            ["version_code"] = 100102018,
            ["version_name"] = "1.1.2",
            ["manifest_version_code"] = 100102018,
            ["update_version_code"] = 100102018,
            ["channel"] = "official",
            ["package"] = "com.bytedance.android.doubaoime",
            ["device_platform"] = "android",
            ["os"] = "android",
            ["os_api"] = "34",
            ["os_version"] = "16",
            ["device_type"] = "Pixel 7 Pro",
            ["device_brand"] = "google",
            ["device_model"] = "Pixel 7 Pro",
            ["resolution"] = "1080*2400",
            ["dpi"] = "420",
            ["language"] = "zh",
            ["timezone"] = 8,
            ["access"] = "wifi",
            ["rom"] = "UP1A.231005.007",
            ["rom_version"] = "UP1A.231005.007",
            ["openudid"] = openudid,
            ["clientudid"] = clientudid,
            ["cdid"] = cdid,
            ["region"] = "CN",
            ["tz_name"] = "Asia/Shanghai",
            ["tz_offset"] = 28800,
            ["sim_region"] = "cn",
            ["carrier_region"] = "cn",
            ["cpu_abi"] = "arm64-v8a",
            ["build_serial"] = "unknown",
            ["not_request_sender"] = 0,
            ["sig_hash"] = "",
            ["google_aid"] = "",
            ["mc"] = "",
            ["serial_number"] = ""
        };
        var body = new Dictionary<string, object>
        {
            ["magic_tag"] = "ss_app_log",
            ["header"] = header,
            ["_gen_time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://log.snssdk.com/service/2/device_register/?" + QueryString(query));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var deviceId = document.RootElement.TryGetProperty("device_id", out var deviceValue) ? deviceValue.ToString() : "";
        var installId = document.RootElement.TryGetProperty("install_id", out var installValue) ? installValue.ToString() : "";
        if (deviceId.Length == 0 || deviceId == "0") throw new InvalidDataException("Doubao IME device registration failed.");
        return new DoubaoImeCredentials { DeviceId = deviceId, InstallId = installId, Cdid = cdid, OpenUdid = openudid, ClientUdid = clientudid };
    }

    private static async Task<string> FetchTokenAsync(string deviceId, string cdid, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string>
        {
            ["device_platform"] = "android",
            ["os"] = "android",
            ["ssmix"] = "a",
            ["_rticket"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["cdid"] = cdid,
            ["channel"] = "official",
            ["aid"] = Aid.ToString(CultureInfo.InvariantCulture),
            ["app_name"] = "oime",
            ["version_code"] = "100102018",
            ["version_name"] = "1.1.2",
            ["device_id"] = deviceId
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://is.snssdk.com/service/settings/v3/?" + QueryString(query));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("x-ss-stub", Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("body=null"))));
        request.Content = new StringContent("body=null", Encoding.UTF8, "application/x-www-form-urlencoded");
        using var response = await Http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var token = document.RootElement.GetProperty("data").GetProperty("settings").GetProperty("asr_config").GetProperty("app_key").GetString() ?? "";
        if (token.Length == 0) throw new InvalidDataException("Doubao IME returned an empty ASR token.");
        return token;
    }

    private static bool IsJwtExpired(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number &&
                exp.GetInt64() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        }
        catch { return false; }
    }

    private static string QueryString(Dictionary<string, string> values) =>
        string.Join("&", values.Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"));
}

internal sealed class DoubaoImeAudioEncoder
{
    private readonly IOpusEncoder _encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
    private readonly short[] _pcm = new short[320];
    private readonly byte[] _output = new byte[1275];

    public byte[] Encode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != 640) throw new ArgumentException("Doubao IME Opus frames must contain 640 bytes of PCM16.");
        for (var index = 0; index < _pcm.Length; index++)
            _pcm[index] = (short)(frame[index * 2] | frame[index * 2 + 1] << 8);
        var length = _encoder.Encode(_pcm, _pcm.Length, _output, _output.Length);
        if (length <= 0) throw new InvalidOperationException("Doubao IME Opus encoding returned no data.");
        return _output[..length].ToArray();
    }
}

internal sealed class DoubaoImeFrameBuffer
{
    private const int FrameBytes = 640;
    private readonly byte[] _buffer = new byte[FrameBytes];
    private int _count;

    public List<byte[]> Append(ReadOnlySpan<byte> pcm)
    {
        var frames = new List<byte[]>();
        var offset = 0;
        while (offset < pcm.Length)
        {
            var take = Math.Min(FrameBytes - _count, pcm.Length - offset);
            pcm.Slice(offset, take).CopyTo(_buffer.AsSpan(_count));
            _count += take;
            offset += take;
            if (_count != FrameBytes) continue;
            frames.Add(_buffer.ToArray());
            _count = 0;
        }
        return frames;
    }

    public byte[]? Flush()
    {
        if (_count == 0) return null;
        Array.Clear(_buffer, _count, FrameBytes - _count);
        var frame = _buffer.ToArray();
        _count = 0;
        return frame;
    }
}

internal static class CredentialStore
{
    private const uint TypeGeneric = 1;
    private const uint PersistLocalMachine = 2;

    public static void Write(string target, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential { Type = TypeGeneric, TargetName = target, CredentialBlobSize = (uint)bytes.Length, CredentialBlob = blob, Persist = PersistLocalMachine, UserName = "apikey" };
            if (!CredWrite(ref credential, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeCoTaskMem(blob); }
    }

    public static string? Read(string target)
    {
        if (!CredRead(target, TypeGeneric, 0, out var pointer)) return Marshal.GetLastWin32Error() == 1168 ? null : throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(credential.CredentialBlob, checked((int)credential.CredentialBlobSize / 2));
        }
        finally { CredFree(pointer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr credential);
}

internal static class TitleGenerator
{
    internal sealed record Result(string Title, string? Description);

    private const int MaxTitleLength = 36;
    internal const string DefaultEffort = "minimal";
    private const int MaxDescriptionLength = 100;
    private const string TitleSchemaJson = """
        {"type":"object","properties":{"title":{"type":"string","description":"Concise task title, at most 36 characters."},"description":{"type":"string","description":"Compact search-oriented summary, at most 100 characters."}},"required":["title","description"],"additionalProperties":false}
        """;
    private static readonly Regex LabeledTitlePattern = new(
        @"^\s*(?:[-*]\s*)?(?:\*\*)?(?:title|标题)(?:\*\*)?\s*[:：]\s*(?<title>.+?)(?=(?:\r?\n|\s+)(?:\*\*)?(?:description|描述)(?:\*\*)?\s*[:：]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex LabeledDescriptionPattern = new(
        @"(?:^|\r?\n|\s)(?:[-*]\s*)?(?:\*\*)?(?:description|描述)(?:\*\*)?\s*[:：]\s*(?<description>.+?)(?:\r?\n|$)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(25) };

    internal static async Task<Result?> GenerateAsync(Program.Config config, string prompt, string? modelHint, string? providerHint, CancellationToken cancellationToken)
    {
        string? baseUrl, apiKey, model, wireApi, effort;
        if (config.TitleMode == "current")
        {
            var codex = CodexConfigFile.Read();
            var providerId = string.IsNullOrWhiteSpace(providerHint) ? codex?.ModelProvider : providerHint;
            var provider = codex?.FindProvider(providerId);
            baseUrl = provider?.BaseUrl;
            apiKey = provider?.Token;
            wireApi = provider?.WireApi;
            model = string.IsNullOrWhiteSpace(modelHint) ? codex?.Model : modelHint;
            effort = codex?.LowestEffort(model) ?? DefaultEffort;
        }
        else
        {
            baseUrl = config.TitleBaseUrl;
            apiKey = CredentialStore.Read(Program.TitleCredentialTarget);
            wireApi = config.TitleWireApi;
            model = config.TitleModel;
            effort = DefaultEffort;
        }
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model)) return null;
        wireApi = string.Equals(wireApi, "responses", StringComparison.OrdinalIgnoreCase) ? "responses" : "chat";
        var plans = new (bool Schema, string? Effort)[] { (true, effort), (false, null) };
        for (var index = 0; index < plans.Length; index++)
        {
            var payload = BuildPayload(wireApi, model, prompt, plans[index].Schema, plans[index].Effort);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(baseUrl, wireApi))
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            using var response = await Client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
                return Extract(ReadContent(wireApi, body)) ?? throw new InvalidOperationException("Title API response did not contain a title.");
            if (index == plans.Length - 1 || response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity))
                throw new InvalidOperationException($"Title API returned HTTP {(int)response.StatusCode}: {Snippet(body)}");
            Program.Log($"Title API rejected the structured payload ({(int)response.StatusCode}); retrying with a reduced request.");
        }
        return null;
    }

    internal static string Endpoint(string baseUrl, string wireApi) =>
        baseUrl.Trim().TrimEnd('/') + (wireApi == "responses" ? "/responses" : "/chat/completions");

    internal static bool IsAvailable(Program.Config? config)
    {
        if (config is null) return false;
        return config.TitleMode switch
        {
            "custom" => config.TitleBaseUrl.Length > 0 && config.TitleModel.Length > 0,
            "current" => CodexConfigFile.Read()?.FindProvider(null)?.BaseUrl is { Length: > 0 },
            _ => false
        };
    }

    internal static Result? Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                var root = JsonNode.Parse(trimmed[start..(end + 1)]);
                var title = Clean(root?["title"]?.GetValue<string>(), MaxTitleLength);
                if (title.Length > 0) return new Result(title, NullIfEmpty(Clean(root?["description"]?.GetValue<string>(), MaxDescriptionLength)));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
        }
        var labeled = LabeledTitlePattern.Match(trimmed);
        if (labeled.Success)
        {
            var title = Clean(labeled.Groups["title"].Value, MaxTitleLength);
            if (title.Length > 0)
            {
                var description = LabeledDescriptionPattern.Match(trimmed);
                return new Result(title, description.Success
                    ? NullIfEmpty(Clean(description.Groups["description"].Value, MaxDescriptionLength))
                    : null);
            }
        }
        var fallback = Clean(trimmed, MaxTitleLength);
        return fallback.Length == 0 ? null : new Result(fallback, null);
    }

    private static JsonObject BuildPayload(string wireApi, string model, string prompt, bool schema, string? effort)
    {
        if (wireApi == "responses")
        {
            var responses = new JsonObject
            {
                ["model"] = model,
                ["stream"] = false,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = prompt } }
                    }
                }
            };
            if (effort is not null) responses["reasoning"] = new JsonObject { ["effort"] = effort };
            if (schema) responses["text"] = new JsonObject { ["format"] = StructuredFormat() };
            return responses;
        }
        var chat = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }
        };
        if (effort is not null) chat["reasoning_effort"] = effort;
        if (schema) chat["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = SchemaDefinition() };
        return chat;
    }

    private static JsonObject StructuredFormat() => new()
    {
        ["type"] = "json_schema",
        ["name"] = "thread_title",
        ["strict"] = true,
        ["schema"] = JsonNode.Parse(TitleSchemaJson)
    };

    private static JsonObject SchemaDefinition() => new()
    {
        ["name"] = "thread_title",
        ["strict"] = true,
        ["schema"] = JsonNode.Parse(TitleSchemaJson)
    };

    private static string? ReadContent(string wireApi, string text)
    {
        try
        {
            var root = JsonNode.Parse(text);
            if (wireApi == "responses")
            {
                foreach (var item in root?["output"]?.AsArray() ?? new JsonArray())
                    foreach (var part in item?["content"]?.AsArray() ?? new JsonArray())
                    {
                        var value = part?["text"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(value)) return value;
                    }
                return null;
            }
            var choices = root?["choices"]?.AsArray();
            var content = choices is { Count: > 0 } ? choices[0]?["message"]?["content"] : null;
            if (content is JsonValue single) return single.GetValue<string>();
            if (content is not JsonArray parts) return null;
            var builder = new StringBuilder();
            foreach (var part in parts) builder.Append(part?["text"]?.GetValue<string>() ?? "");
            return builder.ToString();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    private static string Clean(string? value, int maxLength)
    {
        var text = (value ?? "").Trim().Trim('\u0060', '"', '\'', '“', '”', '「', '」', '*', '#', '\r', '\n', ' ');
        text = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= maxLength ? text : text[..maxLength].TrimEnd();
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static string Snippet(string text) => text.Length <= 300 ? text.Trim() : text[..300].Trim() + "…";
}

internal sealed record CodexProviderInfo(string? BaseUrl, string? Token, string WireApi);

internal sealed class CodexConfigFile(string? model, string? modelProvider, Dictionary<string, CodexProviderInfo> providers, string? modelCatalog = null)
{
    internal string? Model { get; } = model;
    internal string? ModelProvider { get; } = modelProvider;
    internal string? ModelCatalog { get; } = modelCatalog;

    internal CodexProviderInfo? FindProvider(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && providers.TryGetValue(id, out var direct)) return direct;
        return string.IsNullOrWhiteSpace(ModelProvider) ? null : providers.GetValueOrDefault(ModelProvider);
    }

    internal static CodexConfigFile? Read()
    {
        try
        {
            var path = Path.Combine(CodexHome(), "config.toml");
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception error)
        {
            Program.Log($"Codex config read failed: {error.Message}");
            return null;
        }
    }

    internal static string CodexHome()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        return string.IsNullOrWhiteSpace(home) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : home;
    }

    internal string LowestEffort(string? model)
    {
        var slug = string.IsNullOrWhiteSpace(model) ? Model : model;
        if (string.IsNullOrWhiteSpace(slug)) return TitleGenerator.DefaultEffort;
        foreach (var path in CatalogPaths())
        {
            try
            {
                if (!File.Exists(path)) continue;
                var entries = JsonNode.Parse(File.ReadAllText(path))?["models"]?.AsArray();
                var entry = entries?.FirstOrDefault(item => string.Equals(item?["slug"]?.GetValue<string>(), slug, StringComparison.OrdinalIgnoreCase));
                var levels = entry?["supported_reasoning_levels"]?.AsArray();
                if (levels is null || levels.Count == 0) continue;
                return LowestEffortOf(levels.Select(item => item?["effort"]?.GetValue<string>()));
            }
            catch (Exception error)
            {
                Program.Log($"Model catalog read failed: {error.Message}");
            }
        }
        return TitleGenerator.DefaultEffort;
    }

    private IEnumerable<string> CatalogPaths()
    {
        if (!string.IsNullOrWhiteSpace(ModelCatalog))
            yield return Path.IsPathRooted(ModelCatalog) ? ModelCatalog : Path.Combine(CodexHome(), ModelCatalog);
        yield return Path.Combine(CodexHome(), "models_cache.json");
    }

    internal static string LowestEffortOf(IEnumerable<string?> efforts)
    {
        var ranked = efforts.Where(value => !string.IsNullOrWhiteSpace(value)).OrderBy(value => EffortRank(value!)).ToArray();
        return ranked.Length == 0 ? TitleGenerator.DefaultEffort : ranked[0]!;
    }

    private static int EffortRank(string value) => value.ToLowerInvariant() switch
    {
        "none" => 0,
        "minimal" => 1,
        "low" => 2,
        "medium" => 3,
        "high" => 4,
        "xhigh" => 5,
        "max" => 6,
        "ultra" => 7,
        _ => 8
    };

    internal static CodexConfigFile Parse(string text)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[')
            {
                section = line.Trim('[', ']', ' ').Trim();
                continue;
            }
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            var value = Unquote(line[(separator + 1)..]);
            if (key.Length == 0 || value.Length == 0) continue;
            if (!sections.TryGetValue(section, out var bucket)) sections[section] = bucket = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bucket[key] = value;
        }
        var root = sections.GetValueOrDefault("");
        var providers = new Dictionary<string, CodexProviderInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, bucket) in sections)
        {
            if (!name.StartsWith("model_providers.", StringComparison.OrdinalIgnoreCase)) continue;
            var id = name["model_providers.".Length..].Trim('"', ' ');
            var token = bucket.GetValueOrDefault("experimental_bearer_token");
            if (string.IsNullOrWhiteSpace(token) && bucket.TryGetValue("env_key", out var envKey) && !string.IsNullOrWhiteSpace(envKey))
                token = Environment.GetEnvironmentVariable(envKey);
            var wire = bucket.GetValueOrDefault("wire_api") ?? "responses";
            providers[id] = new CodexProviderInfo(
                bucket.GetValueOrDefault("base_url"),
                string.IsNullOrWhiteSpace(token) ? null : token,
                string.Equals(wire, "chat", StringComparison.OrdinalIgnoreCase) ? "chat" : "responses");
        }
        return new CodexConfigFile(root?.GetValueOrDefault("model"), root?.GetValueOrDefault("model_provider"), providers, root?.GetValueOrDefault("model_catalog_json"));
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.LastIndexOf('"');
            var quoted = end > 0 ? trimmed[1..end] : trimmed[1..];
            return quoted.Replace("\\\\", "\\");
        }
        var comment = trimmed.IndexOf('#');
        return (comment >= 0 ? trimmed[..comment] : trimmed).Trim();
    }
}
