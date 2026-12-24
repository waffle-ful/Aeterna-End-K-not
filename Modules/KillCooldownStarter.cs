using System;
using System.Collections;
using System.Collections.Generic;
using EndKnot.Modules;
using Hazel;
using UnityEngine;

namespace EndKnot;

/// <summary>
/// MOD なしのクライアントのキルクールを、好きな秒数で始める。
/// </summary>
/// <remarks>
/// 本編のクライアントは、守護で防がれたキル (FailedProtected) を受けると、その時の設定のキルクールの半分で数え始める。
/// そこで 2 倍の値の設定を送り、防がれたキルを送り、設定を元へ戻す。順番が入れ替わると半分の秒数になるので、
/// 1 人ごとに「設定が出たのを確かめる → 防がれたキル → 少し置いて戻す」を 1 本のコルーチンで進める。
/// </remarks>
internal static class KillCooldownStarter
{
    // 防がれたキルは本来その人が送る物なので、短い間に集中させない
    private const float MinSpacing = 0.4f;
    private const float SettleDelay = 0.1f;
    private const float GiveUpAfter = 10f;

    private static float NextSlot;

    // 送る設定にだけ重ねる値。役職が読み書きする AllPlayerKillCooldown には 2 倍の値を書かない
    // (書くと、間に入った別の呼び出しが 2 倍をさらに 2 倍にしたり、途中で元の値へ戻したりする)
    private static readonly Dictionary<byte, float> SentOverride = [];
    private static readonly Dictionary<byte, int> Sequence = [];

    // 始めると決めてから本人の画面で数え始めるまでの人。その間は本人のボタンが押せる見た目のまま残る
    private static readonly HashSet<byte> Waiting = [];

    /// <summary>クールを始めると決めたが、まだ本人の画面で数え始めていない。この間に届いたキルは通さない</summary>
    public static bool IsWaiting(byte playerId) => Waiting.Contains(playerId);

    public static bool TryGetSentOverride(byte playerId, out float killCooldown) => SentOverride.TryGetValue(playerId, out killCooldown);

    public static void ResetForNewGame()
    {
        // 前の試合のコルーチンが残っていても、番号が合わずに止まる
        foreach (byte id in new List<byte>(Sequence.Keys)) Sequence[id]++;
        SentOverride.Clear();
        Waiting.Clear();
        NextSlot = 0f;
    }

    /// <param name="direct">守護の演出を出さず、MOD 入りのクライアント (ホスト自身も) のタイマーを直に書く</param>
    public static void Start(PlayerControl player, PlayerControl target, float killCooldown, bool direct = false)
    {
        byte id = player.PlayerId;
        int seq = Sequence[id] = Sequence.GetValueOrDefault(id) + 1;

        if (killCooldown > 1f) Waiting.Add(id);
        else Waiting.Remove(id);

        Main.Instance.StartCoroutine(CoStart(player, target, id, killCooldown, seq, direct));
    }

    /// <summary>始めた途中や数え終わり待ちの物をやめて、設定を元へ戻す</summary>
    public static void Cancel(PlayerControl player)
    {
        byte id = player.PlayerId;
        if (Sequence.ContainsKey(id)) Sequence[id]++;
        Waiting.Remove(id);
        if (SentOverride.ContainsKey(id)) Restore(player, id);
    }

    private static IEnumerator CoStart(PlayerControl player, PlayerControl target, byte id, float killCooldown, int seq, bool direct)
    {
        float askedAt = Il2Direct.RealtimeSinceStartup;

        // 設定の送信が止められている間 (会議明けの役職の戻しなど) に始めると、2 倍の設定が届かず半分になる
        while (PlayerGameOptionsSender.IsSendSuppressed(id))
        {
            if (!CanContinue()) yield break;
            yield return null;
        }

        if (!CanContinue()) yield break;

        // イントロ明けと会議明けは全員分がまとめて来る。キルボタンの無い人に順番を使わない
        if (!player.CanUseKillButton() && !player.HasKillButton())
        {
            Waiting.Remove(id);
            if (SentOverride.ContainsKey(id)) Restore(player, id);
            yield break;
        }

        // ホスト自身は手元で済み、直に書く形は防がれたキルを送らないので、順番を取らない
        if (!player.AmOwner && !direct)
        {
            float slot = Math.Max(Il2Direct.RealtimeSinceStartup, NextSlot);
            NextSlot = slot + MinSpacing;

            while (Il2Direct.RealtimeSinceStartup < slot)
            {
                yield return null;
                if (!CanContinue()) yield break;
            }
        }

        // 待った分を引いて、全員のクールが同じ時刻に明けるようにする
        float remaining = Math.Max(killCooldown - (Il2Direct.RealtimeSinceStartup - askedAt), 0.01f);

        SentOverride[id] = direct ? remaining : remaining * 2f;
        Func<bool> sent = PlayerGameOptionsSender.ForceSendImmediately(id);

        float settled = Il2Direct.RealtimeSinceStartup + SettleDelay;

        while (Il2Direct.RealtimeSinceStartup < settled || !sent())
        {
            yield return null;
            if (!CanContinue()) yield break;
        }

        float startedAt = Il2Direct.RealtimeSinceStartup;

        if (direct) SendKillTimer(player, remaining);
        else player.RpcGuardAndKill(target ? target : player, fromSetKCD: true);

        Waiting.Remove(id);

        // 設定と防がれたキルは別の送り方なので、戻しが追い越さないだけの間を置く。短いクールでは次のキルに 2 倍の値が掛からないように早く戻す
        float restoreAt = Il2Direct.RealtimeSinceStartup + Mathf.Clamp(remaining * 0.1f, 0.2f, 0.5f);

        while (Il2Direct.RealtimeSinceStartup < restoreAt)
        {
            yield return null;
            if (!CanContinue()) yield break;
        }

        // 本編のタイマーは、毎フレーム設定のキルクールで頭を切られる。始めた秒数が役職のキルクールより長い時に
        // すぐ戻すと役職のキルクールまで縮むので、数え終わるまで長い方の設定を残す
        if (!SwitchesOwnCooldown(player)) player.ResetKillCooldown(false);

        float roleCooldown = Main.AllPlayerKillCooldown.GetValueOrDefault(id, remaining);

        if (remaining - roleCooldown > 0.5f)
        {
            SentOverride[id] = remaining;
            player.SyncSettings();

            while (remaining - (Il2Direct.RealtimeSinceStartup - startedAt) > 0.5f)
            {
                yield return null;
                if (!CanContinue()) yield break;
            }
        }

        SentOverride.Remove(id);
        player.SyncSettings();
        yield break;

        // false なら後片付けまで済んでいる
        bool CanContinue()
        {
            // 後から始めた方が値を持っているので、そのまま譲る
            if (Sequence.GetValueOrDefault(id) != seq) return false;

            if (player && player.Data != null && !player.Data.Disconnected && GameStates.InGame && !GameStates.IsEnded && !GameStates.IsMeeting && Il2Direct.RealtimeSinceStartup - askedAt < GiveUpAfter + killCooldown)
                return true;

            Restore(player, id);
            return false;
        }
    }

    private static void Restore(PlayerControl player, byte id)
    {
        Waiting.Remove(id);
        SentOverride.Remove(id);
        if (!player || !GameStates.InGame || !Main.PlayerStates.ContainsKey(id)) return;

        if (SwitchesOwnCooldown(player)) player.SyncSettings();
        else player.ResetKillCooldown();
    }

    // この 2 つの役職は、キルした後と会議明けで別のクールを自分で切り替えている
    private static bool SwitchesOwnCooldown(PlayerControl player) => player.GetCustomRole() is CustomRoles.Inhibitor or CustomRoles.Saboteur;

    public static void SendKillTimer(PlayerControl player, float time)
    {
        if (player.AmOwner)
        {
            player.SetKillTimer(time);
            return;
        }

        MessageWriter writer = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, (byte)CustomRPC.SetKillTimer, SendOption.Reliable, player.OwnerId);
        writer.Write(time);
        AmongUsClient.Instance.FinishRpcImmediately(writer);
    }
}
