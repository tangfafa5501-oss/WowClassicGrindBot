using System;
using System.Collections.ObjectModel;
using System.Text;

using Microsoft.Extensions.Logging;

namespace Core;

/// <summary>
/// Command types for text queue. Must match Lua TextCommand values.
/// </summary>
public enum TextCommand
{
    ChatWhisper = 0,
    ChatSay = 1,
    ChatYell = 2,
    ChatEmote = 3,
    ChatParty = 4,
    TargetName = 5,
    TotemName = 6,
    PolestarNav = 7,
    QuestState = 8,
}

public enum ChatMessageType
{
    Whisper,
    Say,
    Yell,
    Emote,
    Party
}

public readonly record struct ChatMessageEntry(DateTime Time, ChatMessageType Type, string Author, string Message);

/// <summary>
/// Reads UTF-8 text from addon cells 98-99 using a unified encoding format.
/// Supports totem names, target names, and chat messages.
/// </summary>
public sealed class TextReader : IReader
{
    private const int CELL_TEXT_DATA = 98;
    private const int CELL_TEXT_META = 99;
    private const int MAX_BUFFER_SIZE = 1024;

    private readonly ILogger<TextReader> logger;
    private readonly VisualPerceptionState? vision;
    private readonly byte[] buffer = new byte[MAX_BUFFER_SIZE];

    private int lastOffset = -1;
    private int expectedOffset = -1;
    private int currentLength;
    private TextCommand currentCommand;

    /// <summary>Count of incomplete/out-of-order pixel text packets dropped.</summary>
    public int DroppedPacketCount { get; private set; }

    /// <summary>Count of state-snapshot packets rejected due to bad checksum.</summary>
    public int ChecksumFailCount { get; private set; }

    /// <summary>Event raised when a totem name is received.</summary>
    public event Action<string>? TotemNameReceived;

    /// <summary>Event raised when a target name is received.</summary>
    public event Action<string>? TargetNameReceived;

    /// <summary>Event raised when a chat message is received.</summary>
    public event Action<ChatMessageType, string, string>? ChatMessageReceived;

    /// <summary>The last totem name received from the addon.</summary>
    public string LastTotemName { get; private set; } = string.Empty;

    /// <summary>The last target name received from the addon.</summary>
    public string LastTargetName { get; private set; } = string.Empty;

    /// <summary>The last Polestar navigation snapshot payload received from the addon.</summary>
    public string LastPolestarNav { get; private set; } = string.Empty;

    /// <summary>The last compact quest-log & completion payload received from DataToColor/Quest.lua.</summary>
    public string LastQuestState { get; private set; } = string.Empty;

    /// <summary>UTC timestamp when LastQuestState was last received.</summary>
    public DateTime LastQuestStateUtc { get; private set; } = DateTime.MinValue;

    /// <summary>Collection of received chat messages for UI binding.</summary>
    public ObservableCollection<ChatMessageEntry> Messages { get; } = [];

    public TextReader(ILogger<TextReader> logger, VisualPerceptionState? vision = null)
    {
        this.logger = logger;
        this.vision = vision;
    }

    public void Reset()
    {
        lastOffset = -1;
        expectedOffset = -1;
        currentLength = 0;
        LastTotemName = string.Empty;
        LastTargetName = string.Empty;
    }

    /// <summary>
    /// Deterministic 8-bit checksum matching Lua DataToColor ComputeTextChecksum ("*XX").
    /// </summary>
    public static byte ComputeChecksum(ReadOnlySpan<byte> bytes)
    {
        byte h = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            h = unchecked((byte)((h * 31) + bytes[i]));
        }
        return h;
    }

    private static bool TryVerifyAndStripChecksum(byte[] buf, int totalLen, out int payloadLen)
    {
        payloadLen = totalLen;
        if (totalLen < 4 || buf[totalLen - 3] != (byte)'*')
            return false;

        int hi = HexVal(buf[totalLen - 2]);
        int lo = HexVal(buf[totalLen - 1]);
        if (hi < 0 || lo < 0)
            return false;

        byte expected = (byte)((hi << 4) | lo);
        byte actual = ComputeChecksum(buf.AsSpan(0, totalLen - 3));
        if (actual != expected)
            return false;

        payloadLen = totalLen - 3;
        return true;

        static int HexVal(byte c) => c switch
        {
            >= (byte)'0' and <= (byte)'9' => c - '0',
            >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
            _ => -1
        };
    }

    public void Update(IAddonDataProvider reader)
    {
        int meta = reader.GetInt(CELL_TEXT_META);
        if (meta == 0)
        {
            if (expectedOffset > 0)
            {
                DroppedPacketCount++;
            }
            lastOffset = -1;
            expectedOffset = -1;
            currentLength = 0;
            return;
        }

        // Decode metadata: cmd(4 bits) | length(10 bits) | offset(10 bits)
        TextCommand cmd = (TextCommand)(meta >> 20);
        int length = (meta >> 10) & 0x3FF;
        int offset = meta & 0x3FF;

        if (length <= 0 || length > MAX_BUFFER_SIZE || offset >= length || (offset % 3) != 0)
        {
            DroppedPacketCount++;
            lastOffset = -1;
            expectedOffset = -1;
            currentLength = 0;
            return;
        }

        // Skip duplicate sample of the currently held 3-byte chunk
        if (offset == lastOffset && cmd == currentCommand && length == currentLength)
            return;

        if (offset == 0)
        {
            if (expectedOffset > 0)
            {
                // Previous packet never finished before a new one started
                DroppedPacketCount++;
            }
            currentCommand = cmd;
            currentLength = length;
            expectedOffset = 0;
        }
        else if (expectedOffset != offset || cmd != currentCommand || length != currentLength)
        {
            // Missed one or more 3-byte chunks (or mid-stream switch) -> drop entire corrupted packet!
            if (expectedOffset >= 0)
            {
                DroppedPacketCount++;
            }
            lastOffset = offset;
            expectedOffset = -1;
            currentLength = 0;
            return;
        }

        lastOffset = offset;

        // Decode 3 UTF-8 bytes from data cell
        int data = reader.GetInt(CELL_TEXT_DATA);
        buffer[offset] = (byte)((data >> 16) & 0xFF);
        if (offset + 1 < length)
            buffer[offset + 1] = (byte)((data >> 8) & 0xFF);
        if (offset + 2 < length)
            buffer[offset + 2] = (byte)(data & 0xFF);

        expectedOffset = offset + 3;

        // Check if message is complete (offset + 3 >= length)
        if (expectedOffset >= length)
        {
            ProcessCompleteMessage();
        }
    }

    private void ProcessCompleteMessage()
    {
        int effectiveLen = currentLength;
        bool requiresChecksum = currentCommand is TextCommand.PolestarNav or TextCommand.QuestState;
        if (requiresChecksum)
        {
            if (!TryVerifyAndStripChecksum(buffer, currentLength, out effectiveLen))
            {
                ChecksumFailCount++;
                lastOffset = -1;
                expectedOffset = -1;
                currentLength = 0;
                return;
            }
        }

        string text = Encoding.UTF8.GetString(buffer, 0, effectiveLen);

        switch (currentCommand)
        {
            case TextCommand.TotemName:
                LastTotemName = text;
                TotemNameReceived?.Invoke(text);
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("Totem name received: {Name}", text);
                break;

            case TextCommand.TargetName:
                LastTargetName = text;
                TargetNameReceived?.Invoke(text);
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("Target name received: {Name}", text);
                break;

            case TextCommand.PolestarNav:
                LastPolestarNav = text;
                vision?.UpdatePolestar(text);
                break;

            case TextCommand.QuestState:
                LastQuestState = text;
                LastQuestStateUtc = DateTime.UtcNow;
                break;

            case TextCommand.ChatWhisper:
            case TextCommand.ChatSay:
            case TextCommand.ChatYell:
            case TextCommand.ChatEmote:
            case TextCommand.ChatParty:
                ProcessChatMessage(text);
                break;
        }

        lastOffset = -1;
        expectedOffset = -1;
        currentLength = 0;
    }

    private void ProcessChatMessage(string text)
    {
        int spaceIdx = text.IndexOf(' ');
        if (spaceIdx == -1)
        {
            logger.LogWarning("Malformed chat message: {Text}", text);
            return;
        }

        string author = text[..spaceIdx];
        string message = text[(spaceIdx + 1)..];

        ChatMessageType chatType = currentCommand switch
        {
            TextCommand.ChatWhisper => ChatMessageType.Whisper,
            TextCommand.ChatSay => ChatMessageType.Say,
            TextCommand.ChatYell => ChatMessageType.Yell,
            TextCommand.ChatEmote => ChatMessageType.Emote,
            TextCommand.ChatParty => ChatMessageType.Party,
            _ => ChatMessageType.Say
        };

        ChatMessageEntry entry = new(DateTime.Now, chatType, author, message);
        Messages.Add(entry);

        ChatMessageReceived?.Invoke(chatType, author, message);

        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(entry.ToString());
    }

    /// <summary>
    /// Clears the last totem name. Call after successfully targeting the totem.
    /// </summary>
    public void ClearTotemName()
    {
        LastTotemName = string.Empty;
    }
}
