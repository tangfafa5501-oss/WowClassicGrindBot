using Game;

using Microsoft.Extensions.Logging;

using System;
using System.Threading;

namespace Core;

public sealed class ExecGameCommand
{
    private readonly ILogger<ExecGameCommand> logger;
    private readonly WowProcessInput input;
    private readonly CancellationToken token;

    public ExecGameCommand(ILogger<ExecGameCommand> logger,
        CancellationTokenSource cts, WowProcessInput input)
    {
        this.logger = logger;
        token = cts.Token;
        this.input = input;
    }

    public void Run(string content) => Run(content, content);

    /// <summary>
    /// Executes a game command with a custom log message.
    /// Use this overload when the command contains sensitive data (e.g., recipient names).
    /// </summary>
    /// <param name="content">The command to execute.</param>
    /// <param name="logMessage">The message to log. Pass null to suppress logging entirely.</param>
    public void Run(string content, string? logMessage)
    {
        if (string.IsNullOrEmpty(content))
        {
            return;
        }

        // fafa 2026-11-27 rule: in-game chat/slash commands are forbidden unless explicitly allowed.
        // Only "/reload" is allowed (fafa 2026-11-27 03:58). Everything else is blocked.
        if (!string.Equals(content.Trim(), "/reload", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Blocked in-game chat command (forbidden by rule): {Command}", logMessage ?? "<redacted>");
            return;
        }

        input.SetForegroundWindow();
        logger.LogInformation("Allowed in-game command: /reload");

        int duration = Random.Shared.Next(100, 250);

        input.PressRandom(ConsoleKey.Enter, token: token);
        token.WaitHandle.WaitOne(duration);

        input.SendText("/reload");
        token.WaitHandle.WaitOne(duration);

        input.PressRandom(ConsoleKey.Enter, token: token);
        token.WaitHandle.WaitOne(duration);
    }
}
