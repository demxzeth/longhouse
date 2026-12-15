using Longhouse.Interop;
using Longhouse.UE5;

namespace Longhouse.Game;

/// <summary>
/// High-level expressive emotes that can be played on Medieval Dynasty NPCs.
/// </summary>
public enum NpcEmoteKind
{
    Wave = 0,
    Nod = 1,
    ShakeHead = 2,
    Cheer = 3,
    Laugh = 4,
    Shrug = 5,
    Point = 6,
    Bow = 7,
    Sit = 8,
    Clap = 9
}

/// <summary>
/// Service for querying NPC workstation/furniture occupancy and triggering emotes or AnimMontages.
/// </summary>
public interface INpcAnimationService
{
    /// <summary>Returns <c>true</c> if the NPC is currently seated or using a furniture/workstation slot.</summary>
    bool IsUsingFurnitureOrWorkstation(nint npcActorPtr);

    /// <summary>Plays a high-level emote animation on the target NPC.</summary>
    bool PlayEmote(nint npcActorPtr, NpcEmoteKind emote);

    /// <summary>Plays a named UE4 <c>UAnimMontage</c> on the target NPC's skeletal mesh anim instance.</summary>
    bool PlayAnimMontageByName(nint npcActorPtr, string montageName, float playRate = 1.0f);

    /// <summary>Stops any active emote or montage on the target NPC.</summary>
    bool StopActiveEmote(nint npcActorPtr, float blendOutSeconds = 0.25f);
}

/// <summary>
/// Default implementation of <see cref="INpcAnimationService"/>.
/// </summary>
public sealed class NpcAnimationService : INpcAnimationService
{
    private static readonly IReadOnlyDictionary<NpcEmoteKind, string> EmoteMontageMap =
        new Dictionary<NpcEmoteKind, string>
        {
            [NpcEmoteKind.Wave] = "AM_NPC_Wave",
            [NpcEmoteKind.Nod] = "AM_NPC_Nod",
            [NpcEmoteKind.ShakeHead] = "AM_NPC_ShakeHead",
            [NpcEmoteKind.Cheer] = "AM_NPC_Cheer",
            [NpcEmoteKind.Laugh] = "AM_NPC_Laugh",
            [NpcEmoteKind.Shrug] = "AM_NPC_Shrug",
            [NpcEmoteKind.Point] = "AM_NPC_Point",
            [NpcEmoteKind.Bow] = "AM_NPC_Bow",
            [NpcEmoteKind.Sit] = "AM_NPC_Sit",
            [NpcEmoteKind.Clap] = "AM_NPC_Clap"
        };

    public bool IsUsingFurnitureOrWorkstation(nint npcActorPtr)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        if (npc.TryGetProperty<byte>("bIsSitting", out byte sitting) && sitting != 0)
        {
            return true;
        }

        if (npc.TryGetProperty<byte>("IsUsingFurniture", out byte usingFurniture) && usingFurniture != 0)
        {
            return true;
        }

        if (npc.TryGetProperty<byte>("bIsWorking", out byte working) && working != 0)
        {
            return true;
        }

        var workstation = npc.GetObjectProperty("CurrentWorkstation")
            ?? npc.GetObjectProperty("OccupiedFurniture")
            ?? npc.GetObjectProperty("InteractionTarget");
        return workstation != null && workstation.IsValid;
    }

    public bool PlayEmote(nint npcActorPtr, NpcEmoteKind emote)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        if (!EmoteMontageMap.TryGetValue(emote, out string? montageName))
        {
            return false;
        }

        return PlayAnimMontageByName(npcActorPtr, montageName, 1.0f);
    }

    public bool PlayAnimMontageByName(nint npcActorPtr, string montageName, float playRate = 1.0f)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0 || string.IsNullOrWhiteSpace(montageName))
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        var montage = UObject.Find(montageName.Trim());
        if (montage == null || !montage.IsValid)
        {
            return false;
        }

        // Delegate to UFunctionCall-backed invocation via helper once bound; fallback to simple PlayAnimMontage.
        var mesh = npc.GetObjectProperty("Mesh");
        if (mesh == null || !mesh.IsValid)
        {
            return false;
        }

        return InvokePlayMontage(npc, montage, Math.Clamp(playRate, 0.1f, 4.0f));
    }

    public bool StopActiveEmote(nint npcActorPtr, float blendOutSeconds = 0.25f)
    {
        if (!NativeHostBridge.IsInitialized || npcActorPtr == 0)
        {
            return false;
        }

        var npc = new UObject(npcActorPtr);
        if (!npc.IsValid)
        {
            return false;
        }

        return npc.InvokeNoParams("StopAnimMontage")
            || npc.InvokeNoParams("StopActiveEmote");
    }

    private static bool InvokePlayMontage(UObject npc, UObject montage, float playRate)
    {
        using var call = UFunctionCall.Create(npc, "PlayAnimMontage");
        if (!call.IsValid)
        {
            return false;
        }

        call.SetObject("AnimMontage", montage)
            .Set("InPlayRate", playRate);
        return call.TryInvoke();
    }
}
