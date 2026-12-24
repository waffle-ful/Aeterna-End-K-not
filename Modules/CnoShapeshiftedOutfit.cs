// Based on https://github.com/haru03741-glitch/TownOfHost_L Core/CustomNetObject.cs (GPL-3.0)
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Hazel;
using InnerNet;
using UnityEngine;

namespace EndKnot.Modules;

/// <summary>
/// CNO が出ている間、MOD なしのクライアントの手元で「変身中の外見」が消えないようにする。
/// </summary>
/// <remarks>
/// MOD なしのクライアントの画面では、CNO は変身中のプレイヤーで、可視化で借りた見る人自身の PlayerInfo から変身中の外見を読む。
/// これが無いと、会議の始まりに本編が全員の体を戻す処理 (ResetForMeeting) が CNO の番で KeyNotFoundException で止まり、
/// その人の画面では死体が片付かず、会議の画面も出ず、投票もできない。
/// 消えるのは、PlayerInfo を受け取った時 (外見を全部入れ替える) と、借りた本人が変身を解いた時。
/// そこで、CNO がある間に送る PlayerInfo には変身中の外見をいつも入れ、変身を解いた人の PlayerInfo は送り直す。
/// </remarks>
internal static class CnoShapeshiftedOutfit
{
    // 変身を解く演出が終わって、クライアントの手元で外見が外れるまで
    private const float RevertDelay = 1.5f;

    // 変身を解いた人と、PlayerInfo を送り直す時刻
    private static readonly Dictionary<byte, float> LostAt = [];

    private static bool AnyCno()
    {
        List<CustomNetObject> all = CustomNetObject.AllObjects;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i] != null && all[i].playerControl) return true;
        }

        return false;
    }

    public static void ResetForNewGame() => LostAt.Clear();

    public static void OnFixedUpdate()
    {
        if (LostAt.Count == 0 || !AmongUsClient.Instance.AmHost || !GameStates.InGame || GameStates.IsMeeting || AntiBlackout.SkipTasks) return;

        float now = Time.realtimeSinceStartup;

        foreach (byte id in LostAt.Where(x => now >= x.Value).Select(x => x.Key).ToArray())
        {
            LostAt.Remove(id);
            PlayerControl pc = id.GetPlayer();
            if (pc && pc.Data && !pc.Data.Disconnected) pc.Data.SendGameData();
        }
    }

    // 会議の始まりの直前に、送り直しを待っている人の分を送り切る
    private static void Flush()
    {
        foreach (byte id in LostAt.Keys.ToArray())
        {
            LostAt.Remove(id);
            PlayerControl pc = id.GetPlayer();
            if (!pc || !pc.Data || pc.Data.Disconnected) continue;

            // 変身を解く演出の途中なら、先に解き終えさせる (後から演出が終わっても、もう外見は外れない)
            if (pc.shapeshifting)
            {
                MessageWriter writer = AmongUsClient.Instance.StartRpcImmediately(pc.NetId, (byte)RpcCalls.Shapeshift, SendOption.Reliable);
                writer.WriteNetObject(pc);
                writer.Write(false);
                AmongUsClient.Instance.FinishRpcImmediately(writer);
            }

            pc.Data.SendGameData();
        }
    }

    [HarmonyPatch(typeof(NetworkedPlayerInfo), nameof(NetworkedPlayerInfo.Serialize))]
    private static class SerializePatch
    {
        [HarmonyPriority(Priority.Last)]
        public static void Prefix(NetworkedPlayerInfo __instance, out bool __state)
        {
            __state = false;
            if (CustomNetObject.AllObjects.Count == 0 || !AmongUsClient.Instance || !AmongUsClient.Instance.AmHost || !GameStates.InGame || !AnyCno()) return;

            // CNO はホストへ変身させてあるので、ホストの PlayerInfo を借りている物は無い
            if (!PlayerControl.LocalPlayer || __instance.PlayerId == PlayerControl.LocalPlayer.PlayerId) return;

            var outfits = __instance.Outfits;
            if (outfits.ContainsKey(PlayerOutfitType.Shapeshifted) || !outfits.ContainsKey(PlayerOutfitType.Default)) return;

            NetworkedPlayerInfo.PlayerOutfit real = outfits[PlayerOutfitType.Default];
            if (real == null) return;

            // 欄は全部埋める。既定値の "missing" が残った PlayerInfo は、受け取った側の別の処理を止める
            outfits[PlayerOutfitType.Shapeshifted] = new NetworkedPlayerInfo.PlayerOutfit
            {
                PlayerName = real.PlayerName,
                ColorId = real.ColorId,
                HatId = "",
                SkinId = "",
                VisorId = "",
                PetId = "",
                NamePlateId = ""
            };

            __state = true;
        }

        public static void Finalizer(NetworkedPlayerInfo __instance, bool __state)
        {
            if (__state) __instance.Outfits.Remove(PlayerOutfitType.Shapeshifted);
        }
    }

    [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.Shapeshift))]
    private static class RevertPatch
    {
        public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl targetPlayer, [HarmonyArgument(1)] bool animate)
        {
            if (!AmongUsClient.Instance.AmHost || !GameStates.InGame || !targetPlayer || __instance.AmOwner || __instance.PlayerId >= 200) return;

            if (targetPlayer.PlayerId != __instance.PlayerId)
            {
                LostAt.Remove(__instance.PlayerId);
                return;
            }

            if (AnyCno()) LostAt[__instance.PlayerId] = Time.realtimeSinceStartup + (animate ? RevertDelay : 0f);
        }
    }

    // ホストは StartMeeting を手元で呼んでから RPC を送る
    [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.StartMeeting))]
    private static class BeforeMeetingPatch
    {
        public static void Prefix()
        {
            if (LostAt.Count == 0 || !AmongUsClient.Instance.AmHost) return;

            try { Flush(); }
            catch (Exception e) { Utils.ThrowException(e); }
        }
    }
}
