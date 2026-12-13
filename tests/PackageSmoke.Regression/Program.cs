using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autofac;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MioKit.Sdk;
using MioKit.Webview2.Core;
using Serilog;

internal static class Program
{
    private const string SettingsName = "MouseEnhanceSettings";
    private const string DragField = "windowDragEnabled";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !args[0].EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Usage: dotnet run --project tests/PackageSmoke.Regression -c Release -- <trusted-local.nupkg>");
            return 2;
        }

        try
        {
            using var package = ZipFile.OpenRead(args[0]);
            using var manifest = JsonDocument.Parse(ReadText(package, "plugin.json"));
            var id = manifest.RootElement.GetProperty("id").GetString();
            var assemblyName = manifest.RootElement.GetProperty("assembly").GetString();
            Check(id == "com.tinyisle.plugin.mouse-enhance" && assemblyName == "MioKit.MouseEnhance.dll",
                "Unexpected plugin identity or assembly entry in plugin.json.");
            Check(manifest.RootElement.GetProperty("metadataVersion").GetString() == "1.0",
                "Unsupported plugin metadata version.");
            _ = NeedEntry(package, manifest.RootElement.GetProperty("icon").GetString()!.Replace('\\', '/'));
            CheckSettingsAssets(package);
            Console.WriteLine("PASS packaged settings page, local resources and manifest icon.");

            // Load only the declared DLL bytes. Dependencies come from this test's normal NuGet restore.
            using var dll = new MemoryStream();
            using (var entry = NeedEntry(package, assemblyName!).Open())
                entry.CopyTo(dll);
            dll.Position = 0;
            var asm = AssemblyLoadContext.Default.LoadFromStream(dll);
            foreach (var reference in asm.GetReferencedAssemblies())
                _ = AssemblyLoadContext.Default.LoadFromAssemblyName(reference);
            CheckRegistrationAndSettings(asm, id!);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL PackageSmoke: {ex.GetBaseException().Message}");
            return 1;
        }
    }

    private static void CheckSettingsAssets(ZipArchive package)
    {
        // Match the real virtual-host mapping: WebView URL / maps to package ui/dist/.
        var page = new Uri("https://settings.invalid/index.html");
        var html = Regex.Replace(ReadText(package, "ui/dist/index.html"), "<!--.*?-->", "", RegexOptions.Singleline);
        var scripts = References("script", "src").ToArray();
        var links = References("link", "href").ToArray();
        Check(scripts.Any(uri => uri.AbsolutePath.EndsWith(".js", StringComparison.Ordinal)) &&
              links.Any(uri => uri.AbsolutePath.EndsWith(".css", StringComparison.Ordinal)),
            "Settings page does not reference a local script and stylesheet.");

        var linked = new HashSet<Uri>();
        foreach (var uri in scripts.Concat(links))
            ReadAsset(uri);

        IEnumerable<Uri> References(string tag, string attribute) =>
            Regex.Matches(html, $"""(?i)<{tag}\b[^>]*?\s{attribute}\s*=\s*["'](?<path>[^"']+)["']""")
                .Select(match => new Uri(page, match.Groups["path"].Value));

        void ReadAsset(Uri uri)
        {
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            Check(uri.Scheme == page.Scheme && uri.Host == page.Host && uri.Port == page.Port &&
                  !path.Contains('\\') && !path.Split('/').Any(part => part is "." or ".."),
                $"Settings resource is outside the virtual host: {uri}");
            if (!linked.Add(uri))
                return;

            var contents = ReadText(package, "ui/dist" + path);
            if (path.EndsWith(".js", StringComparison.Ordinal))
            {
                foreach (Match match in Regex.Matches(contents,
                    """(?:\bfrom\s*|\bimport\s*(?:\(\s*)?)["'](?<path>\./[^"'?#]+\.js)["']"""))
                    ReadAsset(new Uri(uri, match.Groups["path"].Value));
            }
        }
    }

    private static ZipArchiveEntry NeedEntry(ZipArchive package, string name)
    {
        var matches = package.Entries.Where(entry => entry.FullName.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        Check(matches.Length == 1 && matches[0].FullName == name && matches[0].Length > 0,
            $"Missing, empty, mis-cased or duplicate package entry '{name}'.");
        return matches[0];
    }

    private static string ReadText(ZipArchive package, string name)
    {
        using var reader = new StreamReader(NeedEntry(package, name).Open());
        return reader.ReadToEnd();
    }

    private static void CheckRegistrationAndSettings(Assembly asm, string id)
    {
        Type PluginType(string name) => asm.GetType("MouseEnhance." + name, throwOnError: true)!;

        // SDK exposes no public store/bootstrap override. Mirror the in-process DesignMioStore used
        // by the window-drag regression, and supply only the framework logger required by ServiceBridge.
        var factory = typeof(MioObject).Assembly.GetType("MioKit.Sdk.StoreFactory", true)!
            .GetProperty("StoreFactoryFunc", BindingFlags.NonPublic | BindingFlags.Static)!;
        var current = typeof(MioAppContext).GetProperty(nameof(MioAppContext.Current))!;
        var savedFactory = factory.GetValue(null);
        var savedApp = current.GetValue(null);
        var createStore = typeof(Program).GetMethod(nameof(CreateStore), BindingFlags.NonPublic | BindingFlags.Static)!;
        var app = RuntimeHelpers.GetUninitializedObject(typeof(MioAppContext));
        typeof(MioAppContext).GetProperty(nameof(MioAppContext.FrameworkLogger))!.SetValue(app, Log.Logger);
        try
        {
            factory.SetValue(null, Delegate.CreateDelegate(factory.PropertyType, createStore));
            current.SetValue(null, app);

            var registrarType = PluginType("MouseEnhanceRegister");
            var hooks = new RejectHooks();
            var builder = new ContainerBuilder();
            builder.RegisterInstance(hooks).As<IMouseHook>().As<IKeyboardHook>();
            registrarType.GetMethod("RegisterService")!.Invoke(Activator.CreateInstance(registrarType),
                [builder, new ServiceCollection()]);
            using var container = builder.Build();
            var plugin = (PluginBase)container.ResolveKeyed<IPlugin>(id);
            Check(plugin.GetType() == PluginType("MouseEnhancePlugin") && plugin.Id == id,
                "SDK registrar did not register the packaged plugin under the manifest ID.");
            Console.WriteLine("PASS real packaged registrar and dependency loading without startup.");

            // Resolve the real settings service but never call either plugin or input lifecycle.
            var host = new MemoryContext();
            typeof(PluginBase).GetProperty(nameof(PluginBase.Context))!.SetValue(plugin, host);
            var inputType = PluginType("Services.MouseEnhanceService");
            inputType.GetMethod("ReloadSettingsFromPlugin")!.Invoke(container.Resolve(inputType), null);
            var pickerType = PluginType("Services.ExcludeAppPicker");
            var settingsType = PluginType("Services.MouseEnhanceSettingsJsService");
            var settings = container.Resolve(settingsType, new TypedParameter(typeof(Window), null!),
                new TypedParameter(pickerType, container.Resolve(pickerType)));
            using var settingsLifetime = settings as IDisposable;

            var services = new ServiceCollection();
            services.AddSingleton(settingsType, settings);
            using var provider = services.BuildServiceProvider();
            using var transport = new MemoryTransport();
            using var bridge = new ServiceBridge(transport, provider, services);
            _ = transport.Request("GetService");
            var original = ReadEnabled(transport.Request("CallMethod", "Load"));
            var changed = !original;
            Check(ReadEnabled(transport.Request("CallMethod", "Save", DragField, JsonSerializer.Serialize(changed))) == changed,
                "Save returned the wrong setting.");
            Check(ReadEnabled(transport.Request("CallMethod", "Load")) == changed, "Load did not observe the in-memory write.");
            _ = transport.Request("CallMethod", "Save", DragField, JsonSerializer.Serialize(original));
            Check(ReadEnabled(transport.Request("CallMethod", "Load")) == original, "Load did not observe the restored setting.");
            Check(hooks.Attempts == 0 && host.ForbiddenAccesses == 0, "Unexpected input hook or real host data access.");
            Console.WriteLine("PASS real SDK settings bridge Load / Save / Load, with zero hook or host data accesses.");
        }
        finally
        {
            current.SetValue(null, savedApp);
            factory.SetValue(null, savedFactory);
        }
    }

    private static DesignMioStore CreateStore(MioObject owner) => new(owner);
    private static bool ReadEnabled(JsonElement snapshot) => snapshot.GetProperty(DragField).GetBoolean();

    private static void Check(bool condition, string problem)
    {
        if (!condition)
            throw new InvalidOperationException(problem);
    }

    private sealed class MemoryContext : IPluginContext
    {
        public int ForbiddenAccesses { get; private set; }
        public ILogger Logger => Log.Logger;
        public IPluginMetadata Metadata => throw Reject();
        public PluginState RuntimeState => throw Reject();
        public string PluginPath => throw Reject();
        public string PluginDataPath => throw Reject();
        public IPluginIconService Icons => throw Reject();

        private InvalidOperationException Reject()
        {
            ForbiddenAccesses++;
            return new InvalidOperationException("This smoke has no real MioKit host or data directory.");
        }
    }

    private sealed class RejectHooks : IMouseHook, IKeyboardHook
    {
        public int Attempts { get; private set; }
        public bool IsRunning => false;
        public Task StartAsync(CancellationToken _) => throw Reject();
        public Task StopAsync(CancellationToken _) => throw Reject();
        public void RegisterHandler(IMouseInputHandler _) => throw Reject();
        public void UnregisterHandler(IMouseInputHandler _) => throw Reject();
        public void RegisterHandler(IKeyboardInputHandler _) => throw Reject();
        public void UnregisterHandler(IKeyboardInputHandler _) => throw Reject();

        private InvalidOperationException Reject()
        {
            Attempts++;
            return new InvalidOperationException("Global hook operations are forbidden in this smoke.");
        }
    }

    private sealed class MemoryTransport : IWebMessageHandler
    {
        public event EventHandler<string>? MessageReceived;
        private event Action<string>? Reply;
        public bool IsInitialized => true;
        public Dispatcher Dispatcher => Avalonia.Threading.Dispatcher.UIThread;
        public Task InitializeAsync() => Task.CompletedTask;
        public void SendMessage(string json) => Reply?.Invoke(json);
        public void Dispose() => MessageReceived = null;

        public JsonElement Request(string type, string? method = null, params object[] parameters)
        {
            var messageId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            Reply += Capture;
            try
            {
                MessageReceived?.Invoke(this, JsonSerializer.Serialize(new
                {
                    type, messageId, serviceName = SettingsName, methodName = method, parameters
                }));
                var response = completion.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(response.GetProperty("type").GetString() == "methodResult" &&
                      response.GetProperty("success").GetBoolean(), $"SDK bridge failed ({method ?? type}): {response}");
                return response.GetProperty("result");
            }
            finally
            {
                Reply -= Capture;
            }

            void Capture(string json)
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("messageId", out var id) && id.GetString() == messageId)
                    completion.TrySetResult(document.RootElement.Clone());
            }
        }
    }
}
