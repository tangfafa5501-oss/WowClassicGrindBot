using BlazorServer.Services;
using Core;

using Frontend;

using Game;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using PPather;

using Serilog;

using SharedLib;
using SharedLib.Logging;
using Serilog.Templates;
using Serilog.Templates.Themes;

using SharedLib.Converters;

using SixLabors.ImageSharp;

using System;
using System.IO;
using System.Numerics;
using System.Threading;

namespace BlazorServer;

public static class Program
{
    public static void Main(string[] args)
    {
        // Always lock working directory to BlazorServer.exe's own folder so addon_config.json / frame_config.json / Json/
        // are never missed when launched from a different CurrentDirectory.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        while (true)
        {
            bool shutdownRequested = false;

            try
            {
                Log.Information("[Program          ] Starting blazor server");
                var host = CreateApp(args);
                var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
                lifetime.ApplicationStopping.Register(() =>
                {
                    shutdownRequested = true;
                    Log.Warning("[Program          ] Graceful shutdown requested");
                });

                host.Run();
            }
            catch (Exception ex)
            {
                if (shutdownRequested)
                {
                    // We were stopping anyway; don't restart-loop just because Dispose threw.
                    Log.Error(ex, "[Program          ] Exception during shutdown; exiting without restart");
                    break;
                }

                Log.Fatal(ex, "[Program          ] Host crashed – restarting in 3s");
                Thread.Sleep(3000);
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }
    }

    private static WebApplication CreateApp(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders().AddSerilog();

        ConfigureServices(builder.Configuration, builder.Services);

        return ConfigureApp(builder, builder.Environment);
    }

    private static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        ILoggerFactory logFactory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders().AddSerilog();
        });

        services.AddLogging(builder =>
        {
            LoggerSink sink = new();
            builder.Services.AddSingleton(sink);

            Log.Logger = new LoggerConfiguration()
                .ReadFrom.Configuration(configuration)
                .Enrich.FromLogContext()
                .Enrich.With<ShortSourceContextEnricher>()
                .WriteTo.Sink(sink)
                .WriteTo.File(new ExpressionTemplate(LogOutputTemplates.Default),
                    "out.log",
                    rollingInterval: RollingInterval.Day)
                .WriteTo.Debug(new ExpressionTemplate(LogOutputTemplates.Default))
                .WriteTo.Console(new ExpressionTemplate(LogOutputTemplates.Default, theme: TemplateTheme.Literate))
                .CreateLogger();

            builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILogger>(logFactory.CreateLogger(string.Empty));
        });

        Microsoft.Extensions.Logging.ILogger log = logFactory.CreateLogger("Program");

        if (log.IsEnabled(LogLevel.Information))
        {
            log.LogInformation("{Language} {Timestamp}",
                Thread.CurrentThread.CurrentCulture.TwoLetterISOLanguageName,
                DateTimeOffset.Now);
        }

        services.AddStartupConfigurations(configuration);

        services.AddWoWProcess(log);

        services.AddCoreBase(log);

        if (AddonConfig.Exists() && FrameConfig.Exists())
        {
            services.AddCoreNormal(log);
        }
        else
        {
            services.AddCoreConfiguration(log);
        }

        services.AddFrontend();

        services.AddCoreFrontend();

        services.AddSingleton(provider =>
            provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions);

        services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.Converters.Add(new Vector3Converter());
            options.SerializerOptions.Converters.Add(new Vector2Converter());
            options.SerializerOptions.Converters.Add(new Vector4Converter());
        });

        services.Configure<HostOptions>(o =>
        {
            o.ShutdownTimeout = TimeSpan.FromSeconds(1);
        });

        // Automatic WoW disconnect / character-select fast recovery watchdog
        services.AddSingleton<AutoReloginWatchdog>();
        services.AddHostedService(sp => sp.GetRequiredService<AutoReloginWatchdog>());

        // Register mDNS advertising service for http://wowbot.local access
        if(Environment.GetEnvironmentVariable("USE_MDNS") != null)
        {
            services.AddHostedService<MdnsAdvertisingService>();
        }

        services.AddControllers().AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            options.JsonSerializerOptions.Converters.Add(new Vector3Converter());
            options.JsonSerializerOptions.Converters.Add(new Vector2Converter());
            options.JsonSerializerOptions.Converters.Add(new Vector4Converter());
        });

        services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private static WebApplication ConfigureApp(WebApplicationBuilder builder, IWebHostEnvironment env)
    {
        WebApplication app = builder.Build();

        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/Error");
        }

        app.UseStaticFiles();

        app.UseCustomStaticFiles(env);

        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode()
            .AddAdditionalAssemblies(typeof(Frontend._Imports).Assembly);

        app.UseRouting();

        app.UseAntiforgery();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();

            // fafa 2026-11-27 03:58: /reload is the only in-game command the AI/bot may send.
            endpoints.MapGet("/api/reload-ui", (HttpContext ctx) =>
            {
                ExecGameCommand? exec = ctx.RequestServices.GetService<ExecGameCommand>();
                if (exec == null)
                {
                    return "ExecGameCommand not available";
                }
                exec.Run("/reload");
                return "reload sent";
            });

            // Silent addon data flush (Shift+PageDown -> BindPadMacro:flush / /dcflush, zero loading screen)
            endpoints.MapGet("/api/flush", (HttpContext ctx) =>
            {
                WowProcessInput? input = ctx.RequestServices.GetService<WowProcessInput>();
                AddonReader? reader = ctx.RequestServices.GetService<AddonReader>();
                if (input == null) return Results.NotFound("WowProcessInput not available");
                reader?.FullReset();
                input.PressFlushKey();
                return Results.Text("flush sent (Shift+PageDown)");
            });

            // Auto-configure frame_config.json via Shift+PageUp without manual browser clicks
            endpoints.MapGet("/api/auto-frame-config", (HttpContext ctx) =>
            {
                _ = ctx.RequestServices.GetService<IBotController>();
                FrameConfigurator? fc = ctx.RequestServices.GetService<FrameConfigurator>();
                if (fc == null) return Results.NotFound("FrameConfigurator not available (already configured)");
                bool ok = fc.StartAutoConfig();
                return Results.Json(new { ok, saved = fc.Saved, count = fc.DataFrames.Length });
            });

            // Read-only live diagnostic telemetry (Cell 8 Bits1 + Cell 74 CustomTrigger1 + Player state)
            endpoints.MapGet("/api/diag", (HttpContext ctx) =>
            {
                IAddonDataProvider? provider = ctx.RequestServices.GetService<IAddonDataProvider>();
                AddonReader? reader = ctx.RequestServices.GetService<AddonReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                IWowScreen? screen = ctx.RequestServices.GetService<IWowScreen>();
                return Results.Json(new
                {
                    globalTime = reader?.GlobalTime.Value ?? -1,
                    cell8 = provider?.GetInt(8) ?? -1,
                    cell9 = provider?.GetInt(9) ?? -1,
                    cell74 = provider?.GetInt(74) ?? -1,
                    combat = bits?.Combat() ?? false,
                    target = bits?.Target() ?? false,
                    targetDead = bits?.Target_Dead() ?? false,
                    targetCombat = bits?.Target_Combat() ?? false,
                    targetTargetsPlayer = bits?.TargetTarget_PlayerOrPet() ?? false,
                    autoAttack = bits?.Auto_Attack() ?? false,
                    health = player?.HealthCurrent() ?? -1,
                    maxHealth = player?.HealthMax() ?? -1,
                    rage = player?.PTCurrent() ?? -1,
                    cell30 = provider?.GetInt(30) ?? -1,
                    cell33 = provider?.GetInt(33) ?? -1,
                    cell49 = provider?.GetInt(49) ?? -1,
                    minRange = player?.MinRange() ?? -1,
                    maxRange = player?.MaxRange() ?? -1,
                    level = player?.Level.Value ?? -1,
                    xp = player?.PlayerXp.Value ?? -1,
                    mapX = player?.MapX ?? -1,
                    mapY = player?.MapY ?? -1,
                    rect = screen != null
                        ? new { screen.ScreenRect.X, screen.ScreenRect.Y, screen.ScreenRect.Width, screen.ScreenRect.Height }
                        : null
                });
            });

            // Read-only current WGC screenshot for inspecting disconnect / character-select UI
            endpoints.MapGet("/api/wow-shot", (HttpContext ctx) =>
            {
                IWowScreen? screen = ctx.RequestServices.GetService<IWowScreen>();
                if (screen == null)
                {
                    return Results.NotFound("IWowScreen not available");
                }
                screen.Update();
                using MemoryStream ms = new();
                screen.ScreenImage.SaveAsJpeg(ms);
                return Results.Bytes(ms.ToArray(), "image/jpeg");
            });

            // Zero-JPEG millisecond raw RGB24 frame directly from BlazorServer's live WowScreenWGC (<1ms C#)
            // Format: 8-byte little-endian header (uint32 width, uint32 height) + width*height*3 RGB bytes.
            endpoints.MapGet("/api/wow-raw", (HttpContext ctx, int maxW = 720) =>
            {
                IWowScreen? screen = ctx.RequestServices.GetService<IWowScreen>();
                if (screen == null)
                {
                    return Results.NotFound("IWowScreen not available");
                }
                screen.Update();
                SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Bgra32> img = screen.ScreenImage;
                int srcW = img.Width;
                int srcH = img.Height;
                if (srcW < 64 || srcH < 64)
                {
                    return Results.StatusCode(503);
                }
                int step = Math.Max(1, (int)Math.Ceiling(srcW / (double)Math.Clamp(maxW, 320, 1920)));
                int dstW = srcW / step;
                int dstH = srcH / step;
                byte[] buf = new byte[8 + dstW * dstH * 3];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), dstW);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), dstH);
                int outIdx = 8;
                img.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < dstH; y++)
                    {
                        ReadOnlySpan<SixLabors.ImageSharp.PixelFormats.Bgra32> row = accessor.GetRowSpan(y * step);
                        for (int x = 0; x < dstW; x++)
                        {
                            ref readonly var p = ref row[x * step];
                            buf[outIdx++] = p.R;
                            buf[outIdx++] = p.G;
                            buf[outIdx++] = p.B;
                        }
                    }
                });
                return Results.Bytes(buf, "application/octet-stream");
            });

            // Safe UI navigation keys only (Enter / Escape / close-menu / end) for reconnect/menu/camera; never types chat text
            endpoints.MapGet("/api/ui-key", (HttpContext ctx, string key) =>
            {
                WowProcessInput? input = ctx.RequestServices.GetService<WowProcessInput>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                if (input == null) return Results.NotFound("WowProcessInput not available");
                string k = key.ToLowerInvariant();
                if (k == "close-menu")
                {
                    if (bits != null && !bits.GameMenuWindowShown())
                    {
                        return Results.Text("menu already closed");
                    }
                    input.PressRandom(ConsoleKey.Escape);
                    return Results.Text("closed menu via Escape");
                }
                ConsoleKey ck = k switch
                {
                    "enter" => ConsoleKey.Enter,
                    "escape" => ConsoleKey.Escape,
                    "end" => ConsoleKey.End,
                    "backspace" => ConsoleKey.Backspace,
                    "tab" => ConsoleKey.Tab,
                    _ => ConsoleKey.NoName
                };
                if (ck == ConsoleKey.NoName) return Results.BadRequest("Only enter, escape, close-menu, end, backspace, or tab allowed");
                input.PressRandom(ck);
                return Results.Text($"pressed {ck}");
            });

            // Smooth camera zoom via WM_MOUSEWHEEL (negative delta = zoom out to third-person)
            endpoints.MapGet("/api/ui-wheel", (HttpContext ctx, int delta = -120, int steps = 12) =>
            {
                WowProcess? proc = ctx.RequestServices.GetService<WowProcess>();
                IWowScreen? screen = ctx.RequestServices.GetService<IWowScreen>();
                if (proc == null || screen == null) return Results.NotFound("Process/Screen not available");
                steps = Math.Clamp(steps, 1, 30);
                screen.GetRectangle(out Rectangle r);
                int cx = r.Width / 2;
                int cy = r.Height / 2;
                int wparam = (delta << 16);
                int lparam = WinAPI.NativeMethods.MakeLParam(cx, cy);
                nint hwnd = proc.MainWindowHandle;
                for (int i = 0; i < steps; i++)
                {
                    WinAPI.NativeMethods.PostMessage(hwnd, 0x020A, wparam, lparam);
                    Thread.Sleep(45);
                }
                return Results.Text($"wheel delta={delta} steps={steps}");
            });

            // Click at relative coordinates (0..1, 0..1) inside live WoW client rect using native LeftClick
            endpoints.MapGet("/api/ui-click", (HttpContext ctx, double rx, double ry, bool focus = false) =>
            {
                WowProcess? proc = ctx.RequestServices.GetService<WowProcess>();
                WowProcessInput? input = ctx.RequestServices.GetService<WowProcessInput>();
                IWowScreen? screen = ctx.RequestServices.GetService<IWowScreen>();
                if (proc == null || input == null || screen == null) return Results.NotFound("Process/Input/Screen not available");
                nint hwnd = proc.MainWindowHandle;
                if (focus)
                {
                    BringWowToFront(hwnd);
                    Thread.Sleep(150);
                }
                screen.GetRectangle(out Rectangle r);
                int cx = (int)Math.Round(r.Width * rx);
                int cy = (int)Math.Round(r.Height * ry);
                int sx = r.X + cx;
                int sy = r.Y + cy;
                Point pt = new(sx, sy);
                int lparam = WinAPI.NativeMethods.MakeLParam(cx, cy);
                input.SetCursorPos(pt);
                PostMessageW(hwnd, 0x0200, 0, lparam);
                Thread.Sleep(90);
                input.LeftClick(pt);
                return Results.Text($"clicked screen ({sx},{sy}) rel=({rx:F3},{ry:F3}) in rect ({r.X},{r.Y},{r.Width}x{r.Height})");
            });

            // GlueUI-only Unicode text entry (for Character Delete confirmation "DELETE" and Character Creation name).
            // Strictly blocks slash commands and refuses when in-world heartbeat is active.
            endpoints.MapGet("/api/glue-type", (HttpContext ctx, string text, bool clear = false) =>
            {
                if (string.IsNullOrEmpty(text) || text.StartsWith('/'))
                    return Results.BadRequest("Invalid text (slash commands forbidden)");
                WowProcess? proc = ctx.RequestServices.GetService<WowProcess>();
                WowProcessInput? input = ctx.RequestServices.GetService<WowProcessInput>();
                AddonReader? reader = ctx.RequestServices.GetService<AddonReader>();
                if (proc == null || input == null) return Results.NotFound("Process/Input not available");
                if (reader != null)
                {
                    int gt1 = reader.GlobalTime.Value;
                    Thread.Sleep(350);
                    int gt2 = reader.GlobalTime.Value;
                    if (gt1 > 0 && gt2 != gt1)
                        return Results.BadRequest("Refused: character is in-world (GlueUI only)");
                }
                nint hwnd = proc.MainWindowHandle;
                if (clear)
                {
                    for (int i = 0; i < 20; i++)
                    {
                        WinAPI.NativeMethods.PostMessage(hwnd, WinAPI.NativeMethods.WM_KEYDOWN, (int)ConsoleKey.Backspace, 0);
                        WinAPI.NativeMethods.PostMessage(hwnd, WinAPI.NativeMethods.WM_KEYUP, (int)ConsoleKey.Backspace, 0);
                        Thread.Sleep(15);
                    }
                }
                const uint WM_CHAR = 0x0102;
                foreach (char ch in text)
                {
                    PostMessageW(hwnd, WM_CHAR, (nint)ch, 1);
                    Thread.Sleep(45);
                }
                return Results.Text($"typed {text.Length} unicode chars to GlueUI");
            });
            // Local bot status / profile / start-stop endpoints (never sends chat commands)
            endpoints.MapGet("/api/bot-status", (HttpContext ctx) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                CombatLog? clog = ctx.RequestServices.GetService<CombatLog>();
                BagReader? bags = ctx.RequestServices.GetService<BagReader>();
                EquipmentReader? equip = ctx.RequestServices.GetService<EquipmentReader>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                WorldMapAreaDB? wmaDb = ctx.RequestServices.GetService<WorldMapAreaDB>();
                int uiMapId = player?.UIMapId.Value ?? 0;
                string areaName = (uiMapId > 0 && wmaDb != null && wmaDb.TryGet(uiMapId, out WorldMapArea wma)) ? wma.AreaName : string.Empty;
                Vector3 wp = player?.WorldPos ?? Vector3.Zero;
                return Results.Json(new
                {
                    isBotActive = bot?.IsBotActive ?? false,
                    isResting = player?.IsResting() ?? false,
                    nearbyHostileCount = player?.NearbyHostileCount() ?? 0,
                    nearbyNeutralCount = player?.NearbyNeutralCount() ?? 0,
                    travelMode = vision?.TravelMode ?? false,
                    selectedClass = bot?.SelectedClassFilename ?? string.Empty,
                    currentGoal = bot?.GoapAgent?.CurrentGoal?.DisplayName ?? string.Empty,
                    playerClass = player?.Class.ToString() ?? string.Empty,
                    playerRace = player?.Race.ToString() ?? string.Empty,
                    uiMapId,
                    areaName,
                    indoors = bits?.Indoors() ?? false,
                    moving = bits?.Moving() ?? false,
                    runSpeed = player?.RunSpeed ?? 0f,
                    worldX = wp.X,
                    worldY = wp.Y,
                    worldZ = wp.Z,
                    health = player?.HealthCurrent() ?? -1,
                    maxHealth = player?.HealthMax() ?? -1,
                    healthPct = player?.HealthPercent() ?? -1,
                    targetHealthPct = player?.TargetHealthPercent() ?? -1,
                    mobCount = clog?.DamageTakenCount() ?? 0,
                    threatScore = player?.ThreatScore() ?? 0,
                    combat = bits?.Combat() ?? false,
                    dead = bits?.Dead() ?? false,
                    target = bits?.Target() ?? false,
                    targetDead = bits?.Target_Dead() ?? false,
                    facing = player?.Direction ?? -1,
                    minRange = player?.MinRange() ?? -1,
                    maxRange = player?.MaxRange() ?? -1,
                    lastUIError = player?.LastUIError.ToString() ?? string.Empty,
                    level = player?.Level.Value ?? -1,
                    xp = player?.PlayerXp.Value ?? -1,
                    mapX = player?.MapX ?? -1,
                    mapY = player?.MapY ?? -1,
                    money = player?.Money.Value ?? -1,
                    wolfMeatCount = bags?.ItemCount(750) ?? -1,
                    item9543 = bags?.ItemCount(9543) ?? -1,
                    item2187 = bags?.ItemCount(2187) ?? -1,
                    item2188 = bags?.ItemCount(2188) ?? -1,
                    trainerShown = bits?.TrainerFrameShown() ?? false,
                    merchantShown = bits?.MerchantFrameShown() ?? false,
                    gameMenuShown = bits?.GameMenuWindowShown() ?? false,
                    itemsBroken = bits?.Items_Broken() ?? false,
                    softInteract = bits?.SoftInteract() ?? false,
                    softInteractId = player?.SoftInteract_Id ?? 0,
                    bagFree = bags?.SlotCount ?? -1,
                    anyGrey = bags?.AnyGreyItem() ?? false,
                    equipChest = equip?.GetId(5) ?? -1,
                    equipWaist = equip?.GetId(6) ?? -1,
                    equipLegs = equip?.GetId(7) ?? -1,
                    equipFeet = equip?.GetId(8) ?? -1,
                    equipWrist = equip?.GetId(9) ?? -1,
                    equipHands = equip?.GetId(10) ?? -1,
                    equipBack = equip?.GetId(15) ?? -1,
                    equipMainHand = equip?.GetId(16) ?? -1,
                    equipOffHand = equip?.GetId(17) ?? -1,
                    vision = vision?.GetVisionSnapshot(),
                    polestar = vision?.GetPolestarSnapshot(),
                    destination = vision?.GetDestinationSnapshot(),
                    bagItems = bags?.BagItems.ConvertAll(x => new { x.Bag, x.Slot, itemId = x.Item.Entry, x.Count, name = x.Item.Name, quality = x.Item.Quality })
                });
            });

            endpoints.MapPost("/api/vision-state", async (HttpContext ctx) =>
            {
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                if (vision == null) return Results.NotFound("VisualPerceptionState not available");
                VisualPerceptionUpdate? update = await ctx.Request.ReadFromJsonAsync<VisualPerceptionUpdate>();
                if (update == null) return Results.BadRequest("invalid payload");
                vision.UpdateVision(update);
                return Results.Ok(new { ok = true });
            });

            endpoints.MapGet("/api/vision-state", (HttpContext ctx) =>
            {
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                return vision == null ? Results.NotFound("VisualPerceptionState not available") : Results.Json(vision.GetVisionSnapshot());
            });

            endpoints.MapGet("/api/world3d-state", (HttpContext ctx) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonReader? addonReader = ctx.RequestServices.GetService<AddonReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                WorldMapAreaDB? wmaDb = ctx.RequestServices.GetService<WorldMapAreaDB>();

                int uiMapId = player?.UIMapId.Value ?? 0;
                int continentId = 0;
                string areaName = string.Empty;
                if (uiMapId > 0 && wmaDb != null && wmaDb.TryGet(uiMapId, out WorldMapArea wma))
                {
                    continentId = (int)wma.MapID;
                    areaName = wma.AreaName;
                }

                Vector3 wp = player?.WorldPos ?? Vector3.Zero;
                Vector3[] activeRoute = (bot is BotController bcRoute ? bcRoute.RouteInfo?.RouteToWaypoint : null) ?? [];
                float[][] routeNorm = new float[activeRoute.Length][];
                for (int i = 0; i < activeRoute.Length; i++)
                {
                    // RouteToWaypoint is in WoW map 0..100 coords; normalize to 0..1 for world3d_viewer
                    routeNorm[i] = [activeRoute[i].X / 100f, activeRoute[i].Y / 100f];
                }

                var destSnap = vision?.GetDestinationSnapshot();
                bool destActive = destSnap?.Active ?? false;
                float destDistYd = -1f;
                if (destActive && destSnap != null && (wp.X != 0f || wp.Y != 0f))
                {
                    float dx = destSnap.WorldX - wp.X;
                    float dy = destSnap.WorldY - wp.Y;
                    destDistYd = MathF.Sqrt(dx * dx + dy * dy);
                }

                return Results.Json(new
                {
                    ok = player != null && uiMapId > 0,
                    mapId = uiMapId,
                    continentId,
                    areaName,
                    x = (player?.MapX ?? 0f) / 100f,
                    y = (player?.MapY ?? 0f) / 100f,
                    worldX = wp.X,
                    worldY = wp.Y,
                    worldZ = wp.Z,
                    facing = player?.Direction ?? 0f,
                    indoors = bits?.Indoors() ?? false,
                    moving = bits?.Moving() ?? false,
                    swimming = bits?.Swimming() ?? false,
                    falling = bits?.Falling() ?? false,
                    combat = bits?.Combat() ?? false,
                    dead = bits?.Dead() ?? false,
                    corpseInRange = bits?.CorpseInRange() ?? false,
                    corpseX = (player?.CorpseMapX ?? 0f) / 100f,
                    corpseY = (player?.CorpseMapY ?? 0f) / 100f,
                    health = player?.HealthCurrent() ?? 0,
                    maxHealth = player?.HealthMax() ?? 0,
                    level = player?.Level.Value ?? 0,
                    xp = player?.PlayerXp.Value ?? 0,
                    money = player?.Money.Value ?? 0,
                    globalTime = addonReader?.GlobalTime.Value ?? 0,
                    heartbeatAgeMs = addonReader != null ? addonReader.GlobalTime.ElapsedMs() : 0,
                    casting = (player?.IsCasting() ?? false) || (bits?.Channeling() ?? false),
                    mounted = bits?.Mounted() ?? false,
                    onTaxi = bits?.OnTaxi() ?? false,
                    autoAttack = bits?.Any_AutoAttack() ?? false,
                    targetGuid = player?.TargetGuid ?? 0,
                    castCount = player?.CastCount ?? 0,
                    mainHandSwing = player?.MainHandSwing.Value ?? 0,
                    minRange = player?.MinRange() ?? 0,
                    lootShown = bits?.LootFrameShown() ?? false,
                    lootOpenSeq = player?.LootOpenSeq.Value ?? 0,
                    lootableCorpseCount = bot?.GoapAgent?.State?.LootableCorpseCount ?? 0,
                    lastCombatKillCount = bot?.GoapAgent?.State?.LastCombatKillCount ?? 0,
                    softInteract = bits?.SoftInteract() ?? false,
                    softInteractId = player?.SoftInteract_Id ?? 0,
                    softInteractDeadCorpse = (bits?.SoftInteract() ?? false) &&
                        (bits?.SoftInteract_Hostile() ?? false) &&
                        (bits?.SoftInteract_Dead() ?? false) &&
                        !(bits?.SoftInteract_Tagged() ?? false),
                    textDroppedPackets = ctx.RequestServices.GetService<Core.TextReader>()?.DroppedPacketCount ?? 0,
                    textChecksumFails = ctx.RequestServices.GetService<Core.TextReader>()?.ChecksumFailCount ?? 0,
                    merchantShown = bits?.MerchantFrameShown() ?? false,
                    trainerShown = bits?.TrainerFrameShown() ?? false,
                    mailShown = bits?.MailFrameShown() ?? false,
                    targetName = addonReader?.TargetName ?? string.Empty,
                    targetHpPct = player?.TargetHealthPercent() ?? 0,
                    isBotActive = bot?.IsBotActive ?? false,
                    isResting = player?.IsResting() ?? false,
                    nearbyHostileCount = player?.NearbyHostileCount() ?? 0,
                    nearbyNeutralCount = player?.NearbyNeutralCount() ?? 0,
                    travelMode = vision?.TravelMode ?? false,
                    selectedClass = bot?.SelectedClassFilename ?? string.Empty,
                    currentGoal = bot?.GoapAgent?.CurrentGoal?.DisplayName ?? string.Empty,
                    destActive,
                    destDistYd,
                    routeNorm,
                    vision = vision?.GetVisionSnapshot(),
                    polestar = vision?.GetPolestarSnapshot()
                });
            });

            endpoints.MapGet("/api/quest-state", (HttpContext ctx) =>
            {
                Core.TextReader? textReader = ctx.RequestServices.GetService<Core.TextReader>();
                string raw = textReader?.LastQuestState ?? string.Empty;
                DateTime utc = textReader?.LastQuestStateUtc ?? DateTime.MinValue;
                long ageMs = utc == DateTime.MinValue ? -1 : (long)(DateTime.UtcNow - utc).TotalMilliseconds;

                var active = new System.Collections.Generic.List<object>();
                var completed = new System.Collections.Generic.List<int>();
                int frameCode = 0;
                bool bagsValid = false;
                int bagsFree = -1, bagsTotal = 0, bagsGrey = 0, bagsBroken = 0, bagsLowDur = 0;
                int trainSeq = 0, trainLearned = 0, trainNoMoney = 0;
                bool hasStarter = false;
                int starterBag = -1, starterSlot = -1, starterItemId = 0, starterQuestId = 0, starterLinear = 0;
                bool envValid = false, envResting = false;
                int envHostile = 0, envNeutral = 0, envTapped = 0;
                var envNameplates = new System.Collections.Generic.List<object>();

                if (!string.IsNullOrEmpty(raw))
                {
                    foreach (string section in raw.Split(';'))
                    {
                        if (section.StartsWith("A:", StringComparison.Ordinal))
                        {
                            string body = section[2..];
                            if (!string.IsNullOrEmpty(body))
                            {
                                foreach (string item in body.Split('|', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    int eq = item.IndexOf('=');
                                    if (eq <= 0) continue;
                                    if (!int.TryParse(item[..eq], out int qid)) continue;
                                    string rest = item[(eq + 1)..];
                                    int colon = rest.IndexOf(':');
                                    bool isComplete = (colon >= 0 ? rest[..colon] : rest) == "1";
                                    var objs = new System.Collections.Generic.List<object>();
                                    if (colon >= 0)
                                    {
                                        foreach (string o in rest[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                                        {
                                            int sl = o.IndexOf('/');
                                            if (sl > 0 &&
                                                int.TryParse(o[..sl], out int cur) &&
                                                int.TryParse(o[(sl + 1)..], out int req))
                                            {
                                                objs.Add(new { cur, req, done = cur >= req });
                                            }
                                        }
                                    }
                                    active.Add(new { questId = qid, isComplete, objectives = objs });
                                }
                            }
                        }
                        else if (section.StartsWith("C:", StringComparison.Ordinal))
                        {
                            string body = section[2..];
                            foreach (string tok in body.Split(',', StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (int.TryParse(tok, out int qid))
                                    completed.Add(qid);
                            }
                        }
                        else if (section.StartsWith("F:", StringComparison.Ordinal))
                        {
                            _ = int.TryParse(section[2..], out frameCode);
                        }
                        else if (section.StartsWith("B:", StringComparison.Ordinal))
                        {
                            // B:<free>/<total>:<grey>:<broken>:<lowDur>
                            string[] bp = section[2..].Split(':');
                            if (bp.Length >= 1)
                            {
                                string[] ft = bp[0].Split('/');
                                if (ft.Length == 2 &&
                                    int.TryParse(ft[0], out int f) &&
                                    int.TryParse(ft[1], out int t) &&
                                    t > 0)
                                {
                                    bagsValid = true;
                                    bagsFree = f;
                                    bagsTotal = t;
                                }
                            }
                            if (bp.Length >= 2) _ = int.TryParse(bp[1], out bagsGrey);
                            if (bp.Length >= 3) _ = int.TryParse(bp[2], out bagsBroken);
                            if (bp.Length >= 4) _ = int.TryParse(bp[3], out bagsLowDur);
                        }
                        else if (section.StartsWith("T:", StringComparison.Ordinal))
                        {
                            // T:<seq>:<learned>:<noMoney>
                            string[] tp = section[2..].Split(':');
                            if (tp.Length >= 1) _ = int.TryParse(tp[0], out trainSeq);
                            if (tp.Length >= 2) _ = int.TryParse(tp[1], out trainLearned);
                            if (tp.Length >= 3) _ = int.TryParse(tp[2], out trainNoMoney);
                        }
                        else if (section.StartsWith("Q:", StringComparison.Ordinal))
                        {
                            // Q:<bag>:<slot>:<itemId>:<questId>[:<linearSlot>]
                            string[] qp = section[2..].Split(':');
                            if (qp.Length >= 4 &&
                                int.TryParse(qp[0], out int qb) &&
                                int.TryParse(qp[1], out int qs) &&
                                int.TryParse(qp[2], out int qi) &&
                                int.TryParse(qp[3], out int qq) &&
                                qq > 0)
                            {
                                hasStarter = true;
                                starterBag = qb;
                                starterSlot = qs;
                                starterItemId = qi;
                                starterQuestId = qq;
                                if (qp.Length >= 5) _ = int.TryParse(qp[4], out starterLinear);
                            }
                        }
                        else if (section.StartsWith("E:", StringComparison.Ordinal))
                        {
                            // E:<rest>,<hostile>,<neutral>,<tapped>,<npcId:lvl:hpPct:H|N:dist:sx:sy|...>
                            string[] ep = section[2..].Split(',', 5);
                            if (ep.Length >= 4)
                            {
                                envValid = true;
                                envResting = ep[0] == "1";
                                _ = int.TryParse(ep[1], out envHostile);
                                _ = int.TryParse(ep[2], out envNeutral);
                                _ = int.TryParse(ep[3], out envTapped);
                                if (ep.Length >= 5 && !string.IsNullOrEmpty(ep[4]))
                                {
                                    foreach (string mTok in ep[4].Split('|', StringSplitOptions.RemoveEmptyEntries))
                                    {
                                        string[] mp = mTok.Split(':');
                                        if (mp.Length >= 7 &&
                                            int.TryParse(mp[0], out int mNpc) &&
                                            int.TryParse(mp[1], out int mLvl) &&
                                            int.TryParse(mp[2], out int mHp) &&
                                            int.TryParse(mp[4], out int mDist) &&
                                            int.TryParse(mp[5], out int mSx) &&
                                            int.TryParse(mp[6], out int mSy))
                                        {
                                            envNameplates.Add(new
                                            {
                                                npcId = mNpc,
                                                level = mLvl,
                                                hpPct = mHp,
                                                hostile = mp[3] == "H",
                                                distCode = mDist,
                                                sx = mSx,
                                                sy = mSy
                                            });
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                return Results.Json(new
                {
                    ok = !string.IsNullOrEmpty(raw) && ageMs >= 0 && ageMs < 60000,
                    ageMs,
                    frameCode,
                    active,
                    completed,
                    env = new
                    {
                        valid = envValid,
                        isResting = envResting,
                        hostileCount = envHostile,
                        neutralCount = envNeutral,
                        tappedCount = envTapped,
                        nameplates = envNameplates
                    },
                    bags = new
                    {
                        valid = bagsValid,
                        free = bagsFree,
                        total = bagsTotal,
                        grey = bagsGrey,
                        broken = bagsBroken,
                        lowDur = bagsLowDur
                    },
                    trainer = new
                    {
                        seq = trainSeq,
                        learned = trainLearned,
                        noMoney = trainNoMoney > 0
                    },
                    questStarter = new
                    {
                        has = hasStarter,
                        bag = starterBag,
                        slot = starterSlot,
                        linearSlot = starterLinear,
                        itemId = starterItemId,
                        questId = starterQuestId
                    },
                    raw
                });
            });

            endpoints.MapGet("/api/world3d-mesh", (HttpContext ctx, int? mapId, float? wx, float? wy, float radius = 30f, string? mode = null) =>
            {
                PPatherService? pather = ctx.RequestServices.GetService<PPatherService>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                if (pather == null) return Results.NotFound("PPatherService not available");

                int useMap = mapId ?? (player?.UIMapId.Value ?? 0);
                Vector3 wp = player?.WorldPos ?? Vector3.Zero;
                float useWx = wx ?? wp.X;
                float useWy = wy ?? wp.Y;
                if (useMap <= 0) return Results.BadRequest("mapId not available");

                bool isWhiteModel = string.Equals(mode, "whitemodel", StringComparison.OrdinalIgnoreCase);
                var mesh = isWhiteModel
                    ? pather.GetLocalRawGeometry(useMap, useWx, useWy, radius, wp.Z)
                    : pather.GetLocalMesh(useMap, useWx, useWy, radius);
                if (mesh == null) return Results.NotFound("local mesh unavailable");
                return Results.Json(mesh);
            });

            endpoints.MapGet("/api/world3d-path", (HttpContext ctx, int mapId, float fromWx, float fromWy, float fromWz, float toWx, float toWy, float toWz, bool ignoreRoads = false) =>
            {
                IPPather? pather = ctx.RequestServices.GetService<IPPather>();
                if (pather == null) return Results.NotFound("IPPather not available");
                Vector3[] pts = (ignoreRoads && pather is LocalPathingApi localApi)
                    ? localApi.FindWorldRoute(mapId, false, new Vector3(fromWx, fromWy, fromWz), new Vector3(toWx, toWy, toWz), ignoreCostZones: true)
                    : pather.FindWorldRoute(mapId, false, new Vector3(fromWx, fromWy, fromWz), new Vector3(toWx, toWy, toWz));
                float[][] arr = new float[pts.Length][];
                for (int i = 0; i < pts.Length; i++)
                {
                    arr[i] = [pts[i].X, pts[i].Y, pts[i].Z];
                }
                return Results.Json(new { ok = pts.Length > 0, count = pts.Length, points = arr });
            });

            endpoints.MapGet("/api/bot-auto-start", (HttpContext ctx, bool start = false, bool universal = false, string? path = null, string? allowNpcIds = null) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                if (bot is not BotController bc) return Results.NotFound("BotController not available");
                if (vision != null)
                {
                    if (!string.IsNullOrWhiteSpace(allowNpcIds))
                    {
                        var ids = new System.Collections.Generic.List<int>();
                        foreach (string tok in allowNpcIds.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (int.TryParse(tok.Trim(), out int nid) && nid > 0) ids.Add(nid);
                        }
                        vision.SetQuestNpcWhitelist(ids);
                    }
                    else
                    {
                        vision.ClearQuestNpcWhitelist();
                    }
                }
                var res = bc.AutoLoadForCurrentPlayer(forceUniversalPath: universal, customPathFile: path);
                if (res.Ok && start && !bc.IsBotActive)
                {
                    bc.ToggleBotStatus();
                }
                return Results.Json(new
                {
                    ok = res.Ok,
                    classFile = res.ClassFile,
                    pathMode = res.PathMode,
                    detail = res.Detail,
                    isBotActive = bc.IsBotActive,
                    allowedNpcIds = vision?.GetQuestNpcWhitelist() ?? []
                });
            });

            endpoints.MapGet("/api/bot-find-peaks", (HttpContext ctx, float radius = 90f, bool multiFloor = false) =>
            {
                PPatherService? pather = ctx.RequestServices.GetService<PPatherService>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                if (pather == null || player == null) return Results.NotFound("PPatherService/PlayerReader not available");
                var peaks = pather.FindReachableHighPoints(player.UIMapId.Value, player.WorldPos, radius, bits?.Indoors() ?? false, multiFloorOnly: multiFloor);
                return Results.Json(new { uiMapId = player.UIMapId.Value, playerWorld = new[] { player.WorldPos.X, player.WorldPos.Y, player.WorldPos.Z }, count = peaks.Count, peaks });
            });

            endpoints.MapGet("/api/bot-resolve-floor", (HttpContext ctx, float wx, float wy, string floor = "auto", float radius = 14f) =>
            {
                PPatherService? pather = ctx.RequestServices.GetService<PPatherService>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                if (pather == null || player == null) return Results.NotFound("PPatherService/PlayerReader not available");
                var res = pather.ResolveFloorTarget(player.UIMapId.Value, player.WorldPos, wx, wy, floor, radius, bits?.Indoors() ?? false);
                return Results.Json(res);
            });

            endpoints.MapGet("/api/bot-goto", (HttpContext ctx, float wx, float wy, float wz = 0f, string? label = null, string floor = "auto", bool start = true) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                PPatherService? pather = ctx.RequestServices.GetService<PPatherService>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                if (bot is not BotController bc || vision == null) return Results.NotFound("BotController/VisualPerceptionState not available");
                if (string.IsNullOrEmpty(bc.SelectedClassFilename))
                {
                    bc.AutoLoadForCurrentPlayer();
                }

                float tx = wx, ty = wy, tz = wz;
                if (player != null)
                {
                    int curMap = player.UIMapId.Value;
                    bool outdoors = !(bits?.Indoors() ?? false);
                    if (bits?.Swimming() == true)
                    {
                        player.WorldPosZ = 0.2f;
                    }
                    else if ((curMap > 0 && curMap != _lastGotoMapId) || (outdoors && wz != 0f && player.WorldPosZ != 0f && MathF.Abs(player.WorldPosZ - wz) > 60f))
                    {
                        // Reset stale Z after portal, boat, or airship transitions (e.g. Darnassus Z=1318 -> Rut'theran Z=30, Dalaran Z=110 -> Valanaar Z=645)
                        player.WorldPosZ = 0f;
                    }
                    if (curMap > 0)
                        _lastGotoMapId = curMap;
                }
                PPatherService.FloorResolveResult? floorRes = null;
                bool isIndoorsNow = bits?.Indoors() ?? false;
                var psLive = vision.GetPolestarSnapshot();
                if (player != null && psLive.Fresh && psLive.HasFloorZ && psLive.FloorZ != 0f)
                {
                    // Anchor player.WorldPosZ to live Polestar FloorZ, EXCEPT when indoors inside a
                    // cave/mine where Polestar FloorZ reports the outdoor mountain roof (e.g. Z=46.7)
                    // above the real tunnel floor (Z=24.3)! Verify against interior Navmesh first.
                    float candidateZ = psLive.FloorZ;
                    if (isIndoorsNow && pather != null)
                    {
                        var probeRes = pather.ResolveFloorTarget(player.UIMapId.Value, new Vector3(player.WorldPos.X, player.WorldPos.Y, 0f), wx, wy, "auto", 16f, true);
                        if (probeRes.Ok && probeRes.StartZ != 0f && probeRes.StartZ < candidateZ - 5.0f)
                        {
                            candidateZ = probeRes.StartZ;
                        }
                    }
                    player.WorldPosZ = candidateZ;
                }
                if (pather != null && player != null && (wz == 0f || player.WorldPosZ == 0f || !string.Equals(floor, "auto", StringComparison.OrdinalIgnoreCase)))
                {
                    floorRes = pather.ResolveFloorTarget(player.UIMapId.Value, player.WorldPos, wx, wy, floor, 16f, isIndoorsNow);
                    if (floorRes.Ok)
                    {
                        if (wz == 0f || !string.Equals(floor, "auto", StringComparison.OrdinalIgnoreCase))
                        {
                            tx = floorRes.WorldX;
                            ty = floorRes.WorldY;
                            tz = floorRes.WorldZ;
                        }
                        if (player.WorldPosZ == 0 && floorRes.StartZ != 0)
                        {
                            player.WorldPosZ = floorRes.StartZ;
                        }
                    }
                }

                vision.SetDestination(new Vector3(tx, ty, tz), label ?? $"({tx:F1},{ty:F1},{tz:F1})");
                if (start && !bc.IsBotActive)
                {
                    bc.ToggleBotStatus();
                }
                return Results.Json(new { ok = true, isBotActive = bc.IsBotActive, destination = vision.GetDestinationSnapshot(), floorResolve = floorRes });
            });

            endpoints.MapGet("/api/bot-goto-highest", (HttpContext ctx, float radius = 90f, bool multiFloor = true, bool start = true) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                PPatherService? pather = ctx.RequestServices.GetService<PPatherService>();
                PlayerReader? player = ctx.RequestServices.GetService<PlayerReader>();
                AddonBits? bits = ctx.RequestServices.GetService<AddonBits>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                if (bot is not BotController bc || pather == null || player == null || vision == null)
                    return Results.NotFound("Services not available");

                var peaks = pather.FindReachableHighPoints(player.UIMapId.Value, player.WorldPos, radius, bits?.Indoors() ?? false, maxResults: 10, multiFloorOnly: multiFloor);
                if (peaks.Count == 0 && multiFloor)
                {
                    peaks = pather.FindReachableHighPoints(player.UIMapId.Value, player.WorldPos, radius, bits?.Indoors() ?? false, maxResults: 10, multiFloorOnly: false);
                }
                if (peaks.Count == 0)
                    return Results.Json(new { ok = false, reason = "no reachable peak found", count = 0 });

                var top = peaks[0];
                if (string.IsNullOrEmpty(bc.SelectedClassFilename))
                {
                    bc.AutoLoadForCurrentPlayer();
                }
                vision.SetDestination(new Vector3(top.WorldX, top.WorldY, top.WorldZ), $"HighestReachable(Z={top.WorldZ:F1})");
                if (start && !bc.IsBotActive)
                {
                    bc.ToggleBotStatus();
                }
                return Results.Json(new { ok = true, chosen = top, peaks, isBotActive = bc.IsBotActive, destination = vision.GetDestinationSnapshot() });
            });

            endpoints.MapGet("/api/bot-goto-clear", (HttpContext ctx, bool keepTravel = false) =>
            {
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                vision?.ClearDestination(keepTravel);
                return Results.Json(new { ok = true, travelMode = vision?.TravelMode ?? false, destination = vision?.GetDestinationSnapshot() });
            });

            endpoints.MapGet("/api/travel-mode", (HttpContext ctx, bool enabled) =>
            {
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                if (vision == null) return Results.NotFound("VisualPerceptionState not available");
                vision.TravelMode = enabled;
                return Results.Json(new { ok = true, travelMode = vision.TravelMode });
            });

            endpoints.MapGet("/api/bot-load", (HttpContext ctx, string file) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                if (bot == null) return Results.NotFound("IBotController not available");
                bool ok = bot.LoadClassProfile(file);
                return Results.Json(new { ok, selectedClass = bot.SelectedClassFilename });
            });

            endpoints.MapGet("/api/bot-toggle", (HttpContext ctx, bool? active) =>
            {
                IBotController? bot = ctx.RequestServices.GetService<IBotController>();
                VisualPerceptionState? vision = ctx.RequestServices.GetService<VisualPerceptionState>();
                if (bot == null) return Results.NotFound("IBotController not available");
                if (active == false)
                {
                    vision?.ClearQuestNpcWhitelist();
                }
                if (active == null || bot.IsBotActive != active.Value)
                {
                    bot.ToggleBotStatus();
                }
                return Results.Json(new { isBotActive = bot.IsBotActive, selectedClass = bot.SelectedClassFilename });
            });

            endpoints.MapGet("/api/relogin-status", (HttpContext ctx) =>
            {
                AutoReloginWatchdog? wd = ctx.RequestServices.GetService<AutoReloginWatchdog>();
                return wd == null ? Results.NotFound("AutoReloginWatchdog not available") : Results.Json(wd.GetStatus());
            });

            endpoints.MapGet("/api/relogin-toggle", (HttpContext ctx, bool? enabled, bool? always) =>
            {
                AutoReloginWatchdog? wd = ctx.RequestServices.GetService<AutoReloginWatchdog>();
                if (wd == null) return Results.NotFound("AutoReloginWatchdog not available");
                if (enabled.HasValue) wd.Enabled = enabled.Value;
                if (always.HasValue) wd.AlwaysWatch = always.Value;
                return Results.Json(wd.GetStatus());
            });
        });

        return app;
    }

    private static int _lastGotoMapId;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    private static void BringWowToFront(nint hwnd)
    {
        // Standard Win32 Alt-tap allows SetForegroundWindow to raise the WoW window cleanly
        // even when another desktop app currently owns foreground focus.
        keybd_event(0x12, 0, 0, 0);
        keybd_event(0x12, 0, 2, 0);
        ShowWindow(hwnd, 9);
        BringWindowToTop(hwnd);
        WinAPI.NativeMethods.SetForegroundWindow(hwnd);
    }
}