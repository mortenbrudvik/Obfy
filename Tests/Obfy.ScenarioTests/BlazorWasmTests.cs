using System.Net;
using System.Net.Sockets;
using System.Runtime.Loader;
using System.Security.Cryptography;
using dnlib.DotNet;
using Microsoft.Playwright;
using Obfy.Core.Models;
using Obfy.Core.Utilities;
using Shouldly;

namespace Obfy.ScenarioTests;

[Trait("Category", "Platform")]
public class BlazorWasmTests
{
    [PlatformFact(PlatformWorkload.Blazor)]
    public async Task PublishedFrameworkDll_ObfuscatesWithBlazorWasmProfile_AndLoads()
    {
        var fixture = Path.Combine(ScenarioHarness.FindRepoRoot(), "Tests", "Obfy.ScenarioTests", "Fixtures", "BlazorWasmApp");
        var copy = ScenarioHarness.CopyToTemp(fixture);
        try
        {
            var csproj = Path.Combine(copy, "BlazorWasmApp.csproj");
            var publish = ScenarioHarness.DotnetPublish(csproj, "-c Release");
            publish.ExitCode.ShouldBe(0, publish.StdOut + publish.StdErr);

            var frameworkDir = Directory.GetDirectories(Path.Combine(copy, "bin"), "_framework", SearchOption.AllDirectories)
                .FirstOrDefault();
            frameworkDir.ShouldNotBeNull("_framework not found after publish");
            var appDll = Directory.GetFiles(frameworkDir!, "BlazorWasmApp*.dll")
                .FirstOrDefault(p => !p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase));
            appDll.ShouldNotBeNull($"BlazorWasmApp*.dll not in {frameworkDir}");

            var settings = ScenarioHarness.LoadSettings(
                Path.Combine(ScenarioHarness.FindRepoRoot(), "examples", "blazor", "obfy.json"));
            // Exclusions match type.Name. Probe calls Secret so we can invoke after Secret is renamed.
            settings.Exclusions.Types.Add("Probe");
            var output = Path.Combine(frameworkDir, "BlazorWasmApp.obf.dll");
            await ScenarioHarness.ObfuscateAsync(appDll, output, settings);

            settings.RuntimeProfile.ShouldBe(RuntimeProfile.BlazorWasm);
            using (var module = ModuleDefMD.Load(File.ReadAllBytes(output)))
            {
                module.Types.ShouldContain(t => t.Name == "Probe");
                module.Types.ShouldNotContain(t => t.Name == "Secret");
                var il = string.Join(" ", module.Types.SelectMany(t => t.Methods)
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions.Select(i => i.Operand?.ToString() ?? "")));
                il.ShouldNotContain("blazor-secret");
            }

            File.Copy(output, appDll, overwrite: true);
            var alc = new AssemblyLoadContext("blazor-" + Guid.NewGuid().ToString("N"), isCollectible: true);
            alc.Resolving += (_, name) =>
            {
                var path = FindFrameworkAssembly(frameworkDir, name.Name);
                return path != null ? alc.LoadFromAssemblyPath(path) : null;
            };
            try
            {
                var asm = alc.LoadFromAssemblyPath(appDll);
                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (System.Reflection.ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t != null).ToArray()!;
                }

                var probe = types.FirstOrDefault(t => t.Name == "Probe");
                probe.ShouldNotBeNull();
                var ping = probe!.GetMethod("Ping", Type.EmptyTypes);
                ping!.Invoke(null, null).ShouldBe("blazor-secret");
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            ScenarioHarness.TryDelete(copy);
        }
    }

    [PlatformFact(PlatformWorkload.Blazor)]
    public async Task PublishedWebcilWasm_ObfuscatesWithBlazorWasmProfile_AndRendersInBrowser()
    {
        var fixture = Path.Combine(ScenarioHarness.FindRepoRoot(), "Tests", "Obfy.ScenarioTests", "Fixtures", "BlazorWasmApp");
        var copy = ScenarioHarness.CopyToTemp(fixture);
        try
        {
            var csproj = Path.Combine(copy, "BlazorWasmApp.csproj");
            // Post-publish obfuscation injects runtime helpers/trap blocks after ILLink would otherwise have trimmed
            // unreferenced BCL types (e.g. System.FormatException) out of _framework/System.Runtime.*.wasm.
            var publish = ScenarioHarness.DotnetPublish(
                csproj,
                "-c Release -p:WasmEnableWebcil=true -p:PublishTrimmed=false -p:BlazorCacheBootResources=false -p:CompressionEnabled=false -p:BlazorEnableCompression=false");
            publish.ExitCode.ShouldBe(0, publish.StdOut + publish.StdErr);

            var frameworkDirs = Directory.GetDirectories(Path.Combine(copy, "bin"), "_framework", SearchOption.AllDirectories);
            var frameworkDir = frameworkDirs.FirstOrDefault(d =>
                                   d.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                               ?? frameworkDirs.FirstOrDefault();
            frameworkDir.ShouldNotBeNull("published _framework directory not found");

            var wwwrootDir = Path.GetDirectoryName(frameworkDir);
            wwwrootDir.ShouldNotBeNull();
            File.Exists(Path.Combine(wwwrootDir!, "index.html")).ShouldBeTrue($"index.html not found in {wwwrootDir}");

            var appWasm = Directory.GetFiles(frameworkDir!, "BlazorWasmApp*.wasm")
                .FirstOrDefault(p => !p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) &&
                                     !p.EndsWith(".br", StringComparison.OrdinalIgnoreCase));
            appWasm.ShouldNotBeNull($"BlazorWasmApp*.wasm not in {frameworkDir}");

            var originalWasmBytes = await File.ReadAllBytesAsync(appWasm!);
            WebcilContainer.IsWebcilWasm(originalWasmBytes).ShouldBeTrue("published app assembly must be a Webcil .wasm container");
            var originalIntegrity = ComputeSriSha256(originalWasmBytes);

            var settings = ScenarioHarness.LoadSettings(
                Path.Combine(ScenarioHarness.FindRepoRoot(), "examples", "blazor", "obfy.json"));
            settings.RuntimeProfile.ShouldBe(RuntimeProfile.BlazorWasm);
            // RuntimeProfileGating automatically downgrades Aes256 -> Xor and AssemblyProcessor emits compacted #~ tables
            // for BlazorWasm / Webcil. Preserve Roslyn's top-level async <Main>/<Main>$ entry-point pattern so Mono WASM
            // invokes it asynchronously instead of blocking on Task.GetAwaiter().GetResult().
            settings.Exclusions.Types.Add("Program");

            var obfuscatedWasm = Path.Combine(copy, "BlazorWasmApp.obf.wasm");
            await ScenarioHarness.ObfuscateAsync(appWasm!, obfuscatedWasm, settings);

            var obfuscatedWasmBytes = await File.ReadAllBytesAsync(obfuscatedWasm);
            WebcilContainer.IsWebcilWasm(obfuscatedWasmBytes).ShouldBeTrue("obfuscated output must remain a valid Webcil .wasm container");
            WebcilContainer.TryUnwrap(obfuscatedWasmBytes, out var unwrappedPe, out _).ShouldBeTrue("obfuscated Webcil .wasm must unwrap to a valid PE");

            using (var module = ModuleDefMD.Load(unwrappedPe))
            {
                module.Types.ShouldNotContain(t => t.Name == "Secret");
                var il = string.Join(" ", module.Types.SelectMany(t => t.Methods)
                    .Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions.Select(i => i.Operand?.ToString() ?? "")));
                il.ShouldNotContain("blazor-secret");
            }

            await File.WriteAllBytesAsync(appWasm!, obfuscatedWasmBytes);

            var updatedIntegrity = ComputeSriSha256(obfuscatedWasmBytes);
            var updatedBootFiles = UpdateBootManifestIntegrity(frameworkDir!, originalIntegrity, updatedIntegrity);
            updatedBootFiles.ShouldBeGreaterThan(0, $"Expected boot manifest in {frameworkDir} to reference {originalIntegrity}");

            await using var server = StaticFileServer.Start(wwwrootDir!);
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await LaunchBrowserAsync(playwright);
            await using var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();

            var pageErrors = new List<string>();
            var consoleErrors = new List<string>();
            page.PageError += (_, error) => pageErrors.Add(error);
            page.Console += (_, msg) =>
            {
                if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                    consoleErrors.Add(msg.Text);
            };

            var timeoutMs = ScenarioHarness.ScaleTimeout(30_000);
            var response = await page.GotoAsync(server.BaseUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = timeoutMs
            });
            response.ShouldNotBeNull();
            response!.Ok.ShouldBeTrue($"Expected 2xx for {server.BaseUrl}, got {response.Status}");

            var probeLocator = page.Locator("#probe-result");
            try
            {
                await probeLocator.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = timeoutMs
                });
            }
            catch (TimeoutException ex)
            {
                var html = await page.ContentAsync();
                throw new TimeoutException(
                    $"Timed out waiting for #probe-result. PageErrors=[{string.Join("; ", pageErrors)}], ConsoleErrors=[{string.Join("; ", consoleErrors)}], HTML={html}",
                    ex);
            }

            var renderedText = (await probeLocator.InnerTextAsync()).Trim();
            renderedText.ShouldBe(
                "ok:blazor-secret",
                $"PageErrors=[{string.Join("; ", pageErrors)}], ConsoleErrors=[{string.Join("; ", consoleErrors)}]");
            pageErrors.ShouldBeEmpty();
            consoleErrors.ShouldBeEmpty();
        }
        finally
        {
            ScenarioHarness.TryDelete(copy);
        }
    }

    private static string ComputeSriSha256(byte[] data) =>
        "sha256-" + Convert.ToBase64String(SHA256.HashData(data));

    private static int UpdateBootManifestIntegrity(string frameworkDir, string oldIntegrity, string newIntegrity)
    {
        var updatedCount = 0;
        var candidates = Directory.GetFiles(frameworkDir, "blazor.boot*.json")
            .Concat(Directory.GetFiles(frameworkDir, "dotnet*.js"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var file in candidates)
        {
            var text = File.ReadAllText(file);
            if (!text.Contains(oldIntegrity, StringComparison.Ordinal))
                continue;

            File.WriteAllText(file, text.Replace(oldIntegrity, newIntegrity, StringComparison.Ordinal));
            updatedCount++;
        }

        return updatedCount;
    }

    private static async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright)
    {
        var errors = new List<string>();
        var channels = OperatingSystem.IsWindows()
            ? new string?[] { "msedge", null, "chrome" }
            : new string?[] { null, "chrome", "msedge" };

        foreach (var channel in channels)
        {
            try
            {
                var options = new BrowserTypeLaunchOptions { Headless = true };
                if (channel is not null)
                    options.Channel = channel;
                return await playwright.Chromium.LaunchAsync(options);
            }
            catch (PlaywrightException ex)
            {
                errors.Add($"{channel ?? "chromium"}: {ex.Message}");
            }
        }

        throw new InvalidOperationException(
            "Failed to launch a headless Chromium/Edge/Chrome browser via Playwright: " +
            string.Join(" | ", errors));
    }

    private static string? FindFrameworkAssembly(string frameworkDir, string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
            return null;

        var exact = Path.Combine(frameworkDir, assemblyName + ".dll");
        if (File.Exists(exact))
            return exact;

        foreach (var file in Directory.GetFiles(frameworkDir, "*.dll"))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (stem.Equals(assemblyName, StringComparison.OrdinalIgnoreCase))
                return file;
            if (!stem.StartsWith(assemblyName + ".", StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = stem[(assemblyName.Length + 1)..];
            if (!rest.Contains('.'))
                return file;
        }

        return null;
    }

    private sealed class StaticFileServer : IAsyncDisposable
    {
        private readonly string _rootFull;
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serveLoop;

        private StaticFileServer(string rootDir, HttpListener listener, string baseUrl)
        {
            _rootFull = Path.GetFullPath(rootDir);
            if (!_rootFull.EndsWith(Path.DirectorySeparatorChar))
                _rootFull += Path.DirectorySeparatorChar;
            _listener = listener;
            BaseUrl = baseUrl;
            _serveLoop = Task.Run(() => ServeLoopAsync(_cts.Token));
        }

        public string BaseUrl { get; }

        public static StaticFileServer Start(string rootDir)
        {
            Exception? lastError = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var port = AllocateFreePort();
                var prefix = $"http://127.0.0.1:{port}/";
                var listener = new HttpListener();
                listener.Prefixes.Add(prefix);
                try
                {
                    listener.Start();
                    return new StaticFileServer(rootDir, listener, prefix);
                }
                catch (HttpListenerException ex)
                {
                    listener.Close();
                    lastError = ex;
                }
            }

            throw new InvalidOperationException("Failed to start local HttpListener for Blazor WASM test.", lastError);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }

            try
            {
                await _serveLoop;
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }

            _listener.Close();
            _cts.Dispose();
        }

        private async Task ServeLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(context), CancellationToken.None);
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context)
        {
            try
            {
                var rawPath = context.Request.Url?.AbsolutePath ?? "/";
                var relative = Uri.UnescapeDataString(rawPath).TrimStart('/');
                if (string.IsNullOrEmpty(relative))
                    relative = "index.html";

                var candidate = Path.GetFullPath(Path.Combine(_rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(_rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                {
                    if (relative.Equals("favicon.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                        context.Response.Close();
                        return;
                    }

                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    context.Response.Close();
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(candidate);
                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = GetContentType(candidate);
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch
            {
                try
                {
                    context.Response.Abort();
                }
                catch
                {
                    // Ignore transport errors during shutdown.
                }
            }
        }

        private static int AllocateFreePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            return ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        private static string GetContentType(string path) =>
            Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".html" or ".htm" => "text/html; charset=utf-8",
                ".js" or ".mjs" => "application/javascript; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                ".wasm" => "application/wasm",
                ".dll" => "application/octet-stream",
                ".css" => "text/css; charset=utf-8",
                ".dat" or ".bin" => "application/octet-stream",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                _ => "application/octet-stream"
            };
    }
}
