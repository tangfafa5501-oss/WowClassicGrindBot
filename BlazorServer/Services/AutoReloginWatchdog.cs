using Core;

using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

using System;
using System.Threading;
using System.Threading.Tasks;

namespace BlazorServer.Services;

/// <summary>
/// Lightweight automatic disconnect / character-select recovery watchdog.
/// Detects frozen AddonReader GlobalTime, classifies the WoW client screen via
/// WGC button color regions (never touches credentials or sends chat commands),
/// clicks Confirm / Reconnect / Enter World, runs silent Shift+PageDown flush,
/// and resumes the bot if it was active before disconnect.
/// </summary>
public sealed class AutoReloginWatchdog : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FreezeThreshold = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DialogCooldown = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectingCooldown = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan EnterWorldCooldown = TimeSpan.FromSeconds(25);

    private readonly IServiceProvider services;
    private readonly ILogger<AutoReloginWatchdog> logger;

    public volatile bool Enabled = true;
    public volatile bool AlwaysWatch = true;

    public string CurrentState { get; private set; } = "Idle";
    public string LastAction { get; private set; } = string.Empty;
    public int ReloginCount { get; private set; }
    public double LastReloginDurationSec { get; private set; }
    public double FreezeElapsedSec { get; private set; }
    public bool ArmedForRelogin => armedForRelogin;

    private IBotController? bot;
    private int lastGlobalTime = -1;
    private DateTime lastHeartbeatUtc = DateTime.UtcNow;
    private DateTime actionCooldownUntilUtc = DateTime.MinValue;
    private DateTime connectingUntilUtc = DateTime.MinValue;
    private DateTime? disconnectStartedUtc;
    private bool armedForRelogin;
    private bool reloginInProgress;
    private bool resumeBotAfterRelogin;
    private int dialogAttempts;
    private int reconnectAttempts;
    private int charSelectAttempts;

    public AutoReloginWatchdog(IServiceProvider services, ILogger<AutoReloginWatchdog> logger)
    {
        this.services = services;
        this.logger = logger;
    }

    public object GetStatus() => new
    {
        enabled = Enabled,
        alwaysWatch = AlwaysWatch,
        armedForRelogin,
        reloginInProgress,
        state = CurrentState,
        lastAction = LastAction,
        freezeElapsedSec = Math.Round(FreezeElapsedSec, 1),
        reloginCount = ReloginCount,
        lastReloginDurationSec = Math.Round(LastReloginDurationSec, 1)
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give startup services a brief window to initialize.
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[AutoRelogin] Watchdog tick error");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        AddonReader? reader = services.GetService<AddonReader>();
        IWowScreen? screen = services.GetService<IWowScreen>();
        WowProcess? process = services.GetService<WowProcess>();
        WowProcessInput? input = services.GetService<WowProcessInput>();
        PlayerReader? player = services.GetService<PlayerReader>();

        if (reader == null || screen == null || process == null || input == null)
        {
            CurrentState = "WaitingServices";
            return;
        }

        // Before BotController is constructed (e.g. cold start while WoW is already
        // disconnected), NEVER call GetService<IBotController>() because BotController's
        // constructor blocks indefinitely waiting for playerReader.Class != None.
        // Pump screen + addonReader directly until the character is in-world.
        if (bot == null)
        {
            screen.Update();
            reader.Update();
        }

        DateTime now = DateTime.UtcNow;
        int gt = reader.GlobalTime.Value;

        if (gt > 0 && gt != lastGlobalTime)
        {
            lastGlobalTime = gt;
            lastHeartbeatUtc = now;
            FreezeElapsedSec = 0;

            if (bot == null && player != null &&
                Enum.IsDefined(player.Class) && player.Class != UnitClass.None)
            {
                bot = services.GetService<IBotController>();
            }

            if (reloginInProgress)
            {
                double elapsed = disconnectStartedUtc.HasValue
                    ? (now - disconnectStartedUtc.Value).TotalSeconds
                    : 0;
                reloginInProgress = false;
                disconnectStartedUtc = null;
                actionCooldownUntilUtc = DateTime.MinValue;
                connectingUntilUtc = DateTime.MinValue;
                dialogAttempts = 0;
                reconnectAttempts = 0;
                charSelectAttempts = 0;
                ReloginCount++;
                LastReloginDurationSec = elapsed;
                CurrentState = "RecoveringInWorld";
                LastAction = $"Entered world in {elapsed:F1}s; running silent flush";
                logger.LogInformation("[AutoRelogin] World heartbeat resumed after {Elapsed:F1}s; sending silent Shift+PageDown flush", elapsed);

                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                reader.FullReset();
                input.PressFlushKey();

                // Wait up to 6s for PlayerReader class/level to populate before resolving/resuming bot.
                for (int i = 0; i < 12 && !ct.IsCancellationRequested; i++)
                {
                    await Task.Delay(500, ct);
                    if (bot == null)
                    {
                        screen.Update();
                        reader.Update();
                        if (player != null && Enum.IsDefined(player.Class) && player.Class != UnitClass.None)
                        {
                            bot = services.GetService<IBotController>();
                        }
                    }
                    if (player != null && player.Level.Value > 0 && bot != null)
                        break;
                }

                if (resumeBotAfterRelogin && bot != null && !bot.IsBotActive)
                {
                    logger.LogInformation("[AutoRelogin] Resuming bot automatically after relogin");
                    LastAction = $"Relogin #{ReloginCount} complete ({elapsed:F1}s); bot resumed";
                    bot.ToggleBotStatus();
                }
                else
                {
                    LastAction = $"Relogin #{ReloginCount} complete ({elapsed:F1}s)";
                }

                resumeBotAfterRelogin = false;
            }

            CurrentState = "InWorld";
            if (bot != null)
            {
                armedForRelogin = bot.IsBotActive;
            }
            return;
        }

        FreezeElapsedSec = (now - lastHeartbeatUtc).TotalSeconds;
        if (!Enabled)
        {
            CurrentState = "Disabled";
            return;
        }

        if (!armedForRelogin && !AlwaysWatch)
        {
            CurrentState = "Standby";
            return;
        }

        if (now - lastHeartbeatUtc < FreezeThreshold)
        {
            CurrentState = "HeartbeatPaused";
            return;
        }

        if (!reloginInProgress)
        {
            reloginInProgress = true;
            disconnectStartedUtc = now;
            resumeBotAfterRelogin = bot?.IsBotActive == true;
            if (bot?.IsBotActive == true)
            {
                // Pause GOAP inputs while on login/char-select so movement keys aren't sent to menus.
                bot.ToggleBotStatus();
            }
            logger.LogWarning("[AutoRelogin] Heartbeat frozen for {Sec:F1}s (resumeBot={Resume}); starting recovery",
                FreezeElapsedSec, resumeBotAfterRelogin);
        }

        if (now < actionCooldownUntilUtc)
        {
            return;
        }

        screen.Update();
        (double rbtnRed, double cbtnRed, double lbtnRed, double ebtnRed) = MeasureLoginRegions(screen.ScreenImage);

        if (ebtnRed >= 0.22 && lbtnRed < 0.15)
        {
            connectingUntilUtc = DateTime.MinValue;
            dialogAttempts = 0;
            reconnectAttempts = 0;
            CurrentState = "CharSelect";
            if (charSelectAttempts == 0)
            {
                LastAction = $"Pressing Enter on CharSelect (ebtnRed={ebtnRed:F2})";
                logger.LogInformation("[AutoRelogin] CharSelect detected (ebtnRed={Red:F2}) -> pressing background Enter", ebtnRed);
                input.PressRandom(ConsoleKey.Enter);
            }
            else
            {
                LastAction = $"Clicking Enter World + Enter retry #{charSelectAttempts} (ebtnRed={ebtnRed:F2})";
                logger.LogInformation("[AutoRelogin] CharSelect retry #{Retry} (ebtnRed={Red:F2}) -> clicking Enter World + Enter", charSelectAttempts, ebtnRed);
                await ClickClientRelativeAsync(input, screen.ScreenRect, 0.50, 0.918, ct);
                await Task.Delay(250, ct);
                input.PressRandom(ConsoleKey.Enter);
            }
            charSelectAttempts++;
            actionCooldownUntilUtc = DateTime.UtcNow + EnterWorldCooldown;
        }
        else if (now < connectingUntilUtc)
        {
            // While WoW displays "正在连接 / 正在登录游戏服务器", its red "取消" button sits in
            // the exact same rectangle as "确定". Wait out the connection window so we never
            // cancel an in-flight login, while still allowing CharSelect above to fire immediately.
            double rem = (connectingUntilUtc - now).TotalSeconds;
            CurrentState = "Connecting";
            LastAction = $"Waiting server login ({rem:F0}s left)";
        }
        else if (lbtnRed >= 0.30 && rbtnRed >= 0.40)
        {
            dialogAttempts = 0;
            charSelectAttempts = 0;
            CurrentState = "ReconnectButton";
            if (reconnectAttempts == 0)
            {
                // Background Enter triggers WoW's Reconnect button even when Wow.exe is covered
                // behind another window, without moving the user's cursor or stealing focus.
                LastAction = $"Pressing background Enter on Reconnect (rbtnRed={rbtnRed:F2}, lbtnRed={lbtnRed:F2})";
                logger.LogInformation("[AutoRelogin] Reconnect screen detected (rbtnRed={R:F2}, lbtnRed={L:F2}) -> pressing background Enter", rbtnRed, lbtnRed);
                input.PressRandom(ConsoleKey.Enter);
            }
            else
            {
                LastAction = $"Reconnect retry #{reconnectAttempts}: Enter + Click (rbtnRed={rbtnRed:F2}, lbtnRed={lbtnRed:F2})";
                logger.LogInformation("[AutoRelogin] Reconnect retry #{Retry} (rbtnRed={R:F2}, lbtnRed={L:F2}) -> Enter + Click", reconnectAttempts, rbtnRed, lbtnRed);
                input.PressRandom(ConsoleKey.Enter);
                await Task.Delay(250, ct);
                await ClickClientRelativeAsync(input, screen.ScreenRect, 0.50, 0.498, ct);
            }
            reconnectAttempts++;
            DateTime clickedAt = DateTime.UtcNow;
            connectingUntilUtc = clickedAt + ConnectingCooldown;
            actionCooldownUntilUtc = clickedAt + TimeSpan.FromSeconds(2);
        }
        else if (lbtnRed >= 0.30 && rbtnRed < 0.20 && cbtnRed >= 0.30)
        {
            reconnectAttempts = 0;
            charSelectAttempts = 0;
            CurrentState = "DisconnectDialog";
            if (dialogAttempts == 0)
            {
                LastAction = $"Dismissing disconnect dialog via background Enter (cbtnRed={cbtnRed:F2}, lbtnRed={lbtnRed:F2})";
                logger.LogInformation("[AutoRelogin] Disconnect dialog detected (cbtnRed={C:F2}, lbtnRed={L:F2}) -> pressing background Enter", cbtnRed, lbtnRed);
                input.PressRandom(ConsoleKey.Enter);
            }
            else
            {
                LastAction = $"Dismissing disconnect dialog retry #{dialogAttempts} (cbtnRed={cbtnRed:F2}, lbtnRed={lbtnRed:F2})";
                logger.LogInformation("[AutoRelogin] Disconnect dialog retry #{Retry} (cbtnRed={C:F2}, lbtnRed={L:F2}) -> clicking Confirm + Enter", dialogAttempts, cbtnRed, lbtnRed);
                await ClickClientRelativeAsync(input, screen.ScreenRect, 0.50, 0.515, ct);
                await Task.Delay(250, ct);
                input.PressRandom(ConsoleKey.Enter);
            }
            dialogAttempts++;
            actionCooldownUntilUtc = DateTime.UtcNow + DialogCooldown;
        }
        else
        {
            CurrentState = "LoadingOrTransition";
            LastAction = $"Waiting loading/transition (r={rbtnRed:F2}, c={cbtnRed:F2}, l={lbtnRed:F2}, e={ebtnRed:F2})";
        }
    }

    private static (double rbtnRed, double cbtnRed, double lbtnRed, double ebtnRed) MeasureLoginRegions(Image<Bgra32> img)
    {
        if (img.Width < 100 || img.Height < 100)
            return (0, 0, 0, 0);

        // rbtn: upper half of the large "Reconnect" button (covered dark when WOW51900319 modal is open)
        double rbtn = RedRatio(img, 0.46, 0.482, 0.54, 0.502);
        // cbtn: "Confirm" button inside the disconnect popup dialog
        double cbtn = RedRatio(img, 0.46, 0.508, 0.54, 0.524);
        // lbtn: "Logout" button below center on login/disconnect screen
        double lbtn = RedRatio(img, 0.46, 0.575, 0.54, 0.595);
        // ebtn: "Enter World" button at bottom center on character select screen (Forever 1.60.1 sits at y=0.895..0.942)
        double ebtn = RedRatio(img, 0.45, 0.895, 0.55, 0.942);
        return (rbtn, cbtn, lbtn, ebtn);
    }

    private static double RedRatio(Image<Bgra32> img, double x0, double y0, double x1, double y1)
    {
        int sx = Math.Clamp((int)(img.Width * x0), 0, img.Width - 1);
        int ex = Math.Clamp((int)(img.Width * x1), sx + 1, img.Width);
        int sy = Math.Clamp((int)(img.Height * y0), 0, img.Height - 1);
        int ey = Math.Clamp((int)(img.Height * y1), sy + 1, img.Height);

        int hits = 0;
        int total = 0;
        for (int y = sy; y < ey; y += 2)
        {
            for (int x = sx; x < ex; x += 2)
            {
                Bgra32 p = img[x, y];
                total++;
                if (p.R > 85 && p.R > p.G * 1.8 && p.R > p.B * 1.8)
                    hits++;
            }
        }
        return total > 0 ? (double)hits / total : 0;
    }

    private static async Task ClickClientRelativeAsync(WowProcessInput input, Rectangle rect, double rx, double ry, CancellationToken ct)
    {
        // Use WCB's native LeftClick (SetCursorPos + ScreenToClient + PostMessage)
        // because WoW's GlueUI checks real cursor position on WM_LBUTTONDOWN/UP.
        int sx = rect.X + (int)Math.Round(rect.Width * rx);
        int sy = rect.Y + (int)Math.Round(rect.Height * ry);
        Point pt = new(sx, sy);
        input.SetCursorPos(pt);
        await Task.Delay(80, ct);
        input.LeftClick(pt);
    }
}
