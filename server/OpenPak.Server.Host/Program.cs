using OpenPak.Server.Common;
using OpenPak.Server.Core;
using OpenPak.Server.Data;
using OpenPak.Server.Host;
using OpenPak.Server.LoadBalancing;
using OpenPak.Server.LoadBalancing.Bots;
using OpenPak.Server.LoadBalancing.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Configuration: openpak.server.json (generated with defaults if absent) layered under OPENPAK_*
// environment overrides. The positional arg and --require-token flag remain as quick launch overrides.
// Npgsql: accept DateTime of any Kind (the data layer predates timestamptz strictness).
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
var config = ServerConfig.Load("openpak.server.json");
if (args.Length > 0 && !args[0].StartsWith("--")) config.AdvertisedHost = args[0];
if (args.Contains("--require-token")) config.AllowAnonymousLan = false;

// Diagnostics: leveled file+console log (the static Log; migration to ILogger is a separate step).
Log.Level = ResolveLogLevel(args);
var logPath = Path.Combine(AppContext.BaseDirectory, $"openpak-server-{DateTime.Now:yyyyMMdd-HHmmss}.log");
Log.ToFile(logPath);
// Route the Result handling policies' diagnostics (LogAndDrop / Expect) into the server log.
ResultDiagnostics.Warn = Log.Warn;
ResultDiagnostics.Error = Log.Error;
RegisterCrashHandlers();

// Fail fast on a misconfiguration rather than half-starting and failing obscurely once a client connects.
var configErrors = new List<string>();
configErrors.AddRange(config.Server.Validate());
configErrors.AddRange(config.Database.Validate());
if (string.IsNullOrWhiteSpace(config.AdvertisedHost)) configErrors.Add("AdvertisedHost must not be empty.");
if (configErrors.Count > 0)
{
    foreach (var e in configErrors) Log.Error("HOST", $"config error: {e}");
    Log.Flush();
    return 1;
}
if (config.Server.UsesDefaultSecret)
    Log.Warn("HOST", "Server.Secret is the shipped default — change it in openpak.server.json before exposing the server publicly.");

// Generic Host: dependency injection + lifetime (Ctrl-C / SIGTERM graceful shutdown) for the listeners
// and the console. We don't hand our custom args to the host's command-line config (they aren't
// switch-mapped), so the host builder is created without them.
var builder = Host.CreateApplicationBuilder();
// The server's own diagnostics go through the static Log (file + console). Keep the host's ILogger
// pipeline quiet except for warnings so EF Core's per-statement SQL chatter doesn't double the output.
// Fully qualified to avoid clashing with Core's own LogLevel enum that is in scope here.
Microsoft.Extensions.Logging.FilterLoggingBuilderExtensions.AddFilter(
    builder.Logging, "Microsoft", Microsoft.Extensions.Logging.LogLevel.Warning);
builder.Services.AddSingleton(config);
builder.Services.AddDbContextFactory<OpenPakDbContext>(
    (sp, b) => sp.GetRequiredService<ServerConfig>().Database.Configure(b));

// Services plugins resolve via PluginBuilder.Services: the anti-cheat options, the shared game-mode/team
// state, a (Game-thread-only) realm reader, the arena match options, and the kill bus that wires the
// killfeed plugin to the arena scorer.
builder.Services.AddSingleton(sp => sp.GetRequiredService<ServerConfig>().Server.Anticheat);
builder.Services.AddSingleton(sp => sp.GetRequiredService<ServerConfig>().Server.Arena);
builder.Services.AddSingleton<KillBus>();
builder.Services.AddSingleton<GameModeRegistry>();
builder.Services.AddSingleton(sp => new RealmService(sp.GetRequiredService<IDbContextFactory<OpenPakDbContext>>().CreateDbContext()));

// Plugin manager: register built-in plugins, then load any external plugin DLLs from the configured
// directory (each into its own collectible context). The disabled list applies to both.
builder.Services.AddSingleton(sp =>
{
    var mgr = new PluginManager();
    var plugins = sp.GetRequiredService<ServerConfig>().Server.Plugins;
    foreach (var plugin in PluginLoader.BuiltIn())
        mgr.Add(plugin, enabled: !plugins.Disabled.Contains(plugin.Name, StringComparer.OrdinalIgnoreCase));
    var dir = Path.IsPathRooted(plugins.Directory) ? plugins.Directory : Path.Combine(AppContext.BaseDirectory, plugins.Directory);
    mgr.LoadDirectory(dir, plugins.Disabled);
    return mgr;
});

// The relay defers to the plugin manager's live evaluation per event; vanilla (no plugins) = pass-through.
builder.Services.AddSingleton(sp => new RoomRegistry(
    sp.GetRequiredService<PluginManager>().Evaluate,
    sp.GetRequiredService<GameModeRegistry>()));

// Shared per-room world-state: the authority plugin's observer writes it, the world-aware bots read it.
builder.Services.AddSingleton<OpenPak.Server.LoadBalancing.Authority.RoomWorldStateRegistry>();
// Walkable-surface navmeshes (loaded lazily from maps/<name>.navmesh; null when absent → bots fall back to
// player-anchor movement). Mirrors RoomWorldStateRegistry; the bots path on it when a realm maps a map name.
builder.Services.AddSingleton<OpenPak.Server.LoadBalancing.Navigation.NavMeshRegistry>();
// Steam game-server ticket validator. Default is the Null impl (no Steam → public peers fail closed, LAN works);
// the optional OpenPak.Server.Steam project swaps in the real BeginAuthSession validator (see SteamValidatorFactory).
builder.Services.AddSingleton<OpenPak.Server.LoadBalancing.Auth.ISteamTicketValidator>(
    _ => OpenPak.Server.Host.SteamValidatorFactory.Create());
builder.Services.AddSingleton<AdminActionQueue>();
builder.Services.AddSingleton(sp => new ErasureHub { Store = new SqlRewardsStore(sp.GetRequiredService<IDbContextFactory<OpenPakDbContext>>()) });
// Region nodes: home reads the routing table from the account core and asks the Switch adapter which
// country a player is from, so a new room lands on the node for its creator's chosen region or country.
builder.Services.AddSingleton(sp =>
{
    var c = sp.GetRequiredService<ServerConfig>();
    string? env(params string[] names) => names.Select(Environment.GetEnvironmentVariable).FirstOrDefault(v => !string.IsNullOrEmpty(v));
    var url = !string.IsNullOrWhiteSpace(c.Federation.RoutingUrl) ? c.Federation.RoutingUrl : env("OPENPAK_ROUTING_URL");
    var key = !string.IsNullOrWhiteSpace(c.Federation.RoutingKey) ? c.Federation.RoutingKey : env("OPENPAK_ROUTING_KEY");
    if (!string.IsNullOrWhiteSpace(c.Federation.RegionsUrl))
        Log.Warn("Federation", "Federation.RegionsUrl is retired and ignored; set Federation.RoutingUrl (the account core) instead.");
    var nodes = new NodeDirectory(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, c.Federation.IsNode ? null : url, key,
                                  env("OPENPAK_BAAS_URL"), env("NX_INTERNAL_KEY", "OPENPAK_INTERNAL_KEY"));
    // Link at first use: the account core must hold an active link for the console's BAAS user.
    var coreKey = env("ACCOUNT_INTERNAL_KEY", "OPENPAK_INTERNAL_KEY");
    var coreAddr = env("ACCOUNT_GRPC_ADDR") ?? "openpak-account:20001";
    if (!string.IsNullOrEmpty(coreKey) && !c.Federation.IsNode)
        nodes.CoreLinks = new CoreLinks(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, coreAddr, coreKey);
    return nodes;
});
// Auth-token keys: home signs (Ed25519), a node only verifies with home's public key.
builder.Services.AddSingleton(sp =>
{
    var s = sp.GetRequiredService<ServerConfig>().Server;
    var keys = TokenKeys.FromConfig(s.Secret, s.TokenSigningKey, s.TokenPublicKey);
    Log.Info("HOST", keys.CanMint
        ? $"auth tokens: Ed25519, public key {keys.PublicKeyBase64} (give region nodes this as Server.TokenPublicKey)"
        : "auth tokens: verify-only (region node)");
    return keys;
});
builder.Services.AddHostedService<OpenPak.Server.Host.RegionsRefreshService>();
// Health/players over TCP: the only thing outside this process that can tell a
// running server from a silent one, since everything else here speaks UDP.
builder.Services.AddHostedService<OpenPak.Server.Host.HealthHostedService>();
builder.Services.AddSingleton<BotManager>();
builder.Services.AddSingleton<BotIdentityGenerator>();
builder.Services.AddHostedService<ListenersHostedService>();
builder.Services.AddHostedService<ConsoleHostedService>();

var host = builder.Build();

// Load plugins (collect their interceptors/commands/hooks) before listeners accept traffic.
host.Services.GetRequiredService<PluginManager>().ConfigureAll(host.Services);

// One-time startup (schema, bootstrap code, realm seeding, config MOTDs) before listeners go live.
StartupInitializer.Run(host.Services, config, logPath);

await host.RunAsync();
Log.Info("HOST", "OpenPak.Server stopped.");
Log.Flush();
return 0;

static LogLevel ResolveLogLevel(string[] args)
{
    if (args.Contains("--trace")) return LogLevel.Trace;
    if (args.Contains("--debug")) return LogLevel.Debug;
    var env = Environment.GetEnvironmentVariable("OPENPAK_LOG");
    return Enum.TryParse<LogLevel>(env, ignoreCase: true, out var lvl) ? lvl : LogLevel.Info;
}

static void RegisterCrashHandlers()
{
    // Make crashes loud and recorded. An unhandled exception on any thread, or a faulted Task nobody
    // awaited, would otherwise kill the process silently — which looks exactly like the client
    // "getting kicked" (the server stops replying and the client times out).
    AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        Log.Error("FATAL", $"Unhandled exception (terminating={e.IsTerminating}): " +
                           Redact.Scrub($"{(e.ExceptionObject as Exception)?.ToString() ?? e.ExceptionObject?.ToString()}"));
        Log.Flush();
    };
    TaskScheduler.UnobservedTaskException += (_, e) =>
    {
        Log.Exception("FATAL", "Unobserved task exception", e.Exception);
        e.SetObserved();
        Log.Flush();
    };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => { Log.Info("HOST", "process exiting"); Log.Flush(); };
}
