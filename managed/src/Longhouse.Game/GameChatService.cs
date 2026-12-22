using System.Runtime.InteropServices;
using Longhouse.Butter;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// Service for writing chat and color-coded system messages directly into the vanilla
/// Medieval Dynasty in-game chat window (opened with <c>Y</c>).
/// </summary>
public interface IGameChatService
{
    /// <summary>Returns <c>true</c> when a live player controller and character exist in the world.</summary>
    bool IsAvailable { get; }

    /// <summary>Sends a chat message into the vanilla chat window under the specified sender label.</summary>
    bool SendChatMessage(string senderLabel, string message);

    /// <summary>
    /// Sends a color-coded system message into the vanilla chat window (Info = gold, Warning = amber,
    /// Error = red), falling back to <c>Client_UpdateChat</c> when the system-message RPC is unavailable.
    /// </summary>
    bool SendSystemMessage(string message, OverlayToastSeverity severity = OverlayToastSeverity.Info);
}

/// <summary>
/// Default <see cref="IGameChatService"/> backed by <c>PC_Player_C::Client_UpdateChat</c> and
/// <c>PC_Player_C::Client_ReceiveSystemMessageOnChat</c>.
/// </summary>
public sealed class GameChatService : IGameChatService
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FSlateColorData
    {
        public float R;
        public float G;
        public float B;
        public float A;
        public byte ColorUseRule; // 0 = UseColor_Specified
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
        public long Pad3;
        public long Pad4;
        public int Pad5;
    }

    public bool IsAvailable
    {
        get
        {
            var pc = GameObjectResolver.FindPlayerController();
            var player = GameObjectResolver.FindPlayerCharacter();
            return pc != null && pc.IsValid && player != null && player.IsValid;
        }
    }

    public bool SendChatMessage(string senderLabel, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var pc = ResolveLivePlayerController();
        if (pc == null)
        {
            return false;
        }

        using var call = UFunctionCall.Create(pc, "Client_UpdateChat");
        if (!call.IsValid)
        {
            return false;
        }

        call.SetString("PlayerNick", string.IsNullOrWhiteSpace(senderLabel) ? "Mod" : senderLabel.Trim())
            .SetString("MessageContent", message)
            .SetObject("Sender", 0)
            .SetString("PlayerNetID", string.Empty);

        return call.TryInvoke();
    }

    public bool SendSystemMessage(string message, OverlayToastSeverity severity = OverlayToastSeverity.Info)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var pc = ResolveLivePlayerController();
        if (pc == null)
        {
            return false;
        }

        using (var sysCall = UFunctionCall.Create(pc, "Client_ReceiveSystemMessageOnChat"))
        {
            if (sysCall.IsValid)
            {
                var color = severity switch
                {
                    OverlayToastSeverity.Error => new FSlateColorData { R = 0.95f, G = 0.30f, B = 0.30f, A = 1f, ColorUseRule = 0 },
                    OverlayToastSeverity.Warning => new FSlateColorData { R = 0.95f, G = 0.65f, B = 0.20f, A = 1f, ColorUseRule = 0 },
                    _ => new FSlateColorData { R = 0.95f, G = 0.85f, B = 0.55f, A = 1f, ColorUseRule = 0 }
                };

                sysCall.SetString("UncensoredMessage", message)
                    .SetString("CensoredMessage", message)
                    .Set("MessageColor", color)
                    .SetString("Player Net ID", string.Empty);

                if (sysCall.TryInvoke())
                {
                    return true;
                }
            }
        }

        string fallbackLabel = severity switch
        {
            OverlayToastSeverity.Error => "[Ошибка]",
            OverlayToastSeverity.Warning => "[Внимание]",
            _ => "[Система]"
        };

        return SendChatMessage(fallbackLabel, message);
    }

    private static UObject? ResolveLivePlayerController()
    {
        var pc = GameObjectResolver.FindPlayerController();
        var player = GameObjectResolver.FindPlayerCharacter();
        if (pc == null || !pc.IsValid || player == null || !player.IsValid)
        {
            return null;
        }

        return pc;
    }
}
