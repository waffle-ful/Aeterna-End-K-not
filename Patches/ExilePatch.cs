using System;
using System.Diagnostics;
using System.Linq;
using AmongUs.Data;
using EndKnot.Modules;
using EndKnot.Roles;
using HarmonyLib;
using Hazel;

namespace EndKnot.Patches;

internal static class ExileControllerWrapUpPatch
{
    public static NetworkedPlayerInfo LastExiled;
    public static Stopwatch Stopwatch;

    public static void WrapUpPostfix(NetworkedPlayerInfo exiled)
    {
        if (!AmongUsClient.Instance.AmHost) return;

        try { EndKnot.Modules.Companion.CompanionEventEmitter.OnEject(exiled); } catch { } // AI実況相棒アプリ向けイベント (OFF 時は即 return)

        var decidedWinner = false;

        if (!Collector.CollectorWin(false) && exiled != null)
        {
            //exiled.IsDead = true;
            Main.PlayerStates[exiled.PlayerId].deathReason = PlayerState.DeathReason.Vote;
            CustomRoles role = exiled.GetCustomRole();

            if (Main.EnumeratePlayerControls().Any(x => x.Is(CustomRoles.Innocent) && !x.IsAlive() && x.GetRealKiller()?.PlayerId == exiled.PlayerId))
            {
                if (!Options.InnocentCanWinByImp.GetBool() && role.IsImpostor())
                    Logger.Info("The exiled player is an impostor, but the Innocent cannot win due to the settings", "Exeiled Winner Check");
                else
                {
                    CustomWinnerHolder.SetWinnerOrAdditonalWinner(CustomWinner.Innocent);

                    Main.EnumeratePlayerControls()
                        .Where(x => x.Is(CustomRoles.Innocent) && !x.IsAlive() && x.GetRealKiller()?.PlayerId == exiled.PlayerId)
                        .Do(x => CustomWinnerHolder.WinnerIds.Add(x.PlayerId));

                    decidedWinner = true;
                }
            }

            if (role.Is(Team.Impostor) || role.Is(Team.Neutral))
                Stressed.OnNonCrewmateEjected();
            else
                Stressed.OnCrewmateEjected();

            if (role.Is(Team.Impostor))
                Damocles.OnImpostorEjected();
            else
            {
                Cantankerous.OnCrewmateEjected();
                Mafioso.OnCrewmateEjected();
                Damocles.OnCrewmateEjected();
            }

            if (role == CustomRoles.Jester)
            {
                if (decidedWinner) CustomWinnerHolder.ShiftWinnerAndSetWinner(CustomWinner.Jester);
                else CustomWinnerHolder.ResetAndSetWinner(CustomWinner.Jester);

                CustomWinnerHolder.WinnerIds.Add(exiled.PlayerId);
                decidedWinner = true;
            }

            if (Executioner.CheckExileTarget(exiled)) decidedWinner = true;

            if (CustomWinnerHolder.WinnerTeam != CustomWinner.Terrorist)
            {
                Main.PlayerStates[exiled.PlayerId].SetDead();
                Twins.CheckFollowingSuicide(exiled.PlayerId, isExiled: true);
                Madmate.CheckRevenge(exiled.PlayerId);
            }
        }

        if (exiled != null) Akazukin.OnAnyExile(exiled.PlayerId);

        Witch.RemoveSpelledPlayer();

        Swapper.OnExileFinish();

        foreach (PlayerControl pc in Main.CachedAllPlayerControls())
        {
            if (pc.Is(CustomRoles.Warlock))
            {
                Warlock.CursedPlayers[pc.PlayerId] = null;
                Warlock.IsCurseAndKill[pc.PlayerId] = false;
            }

            pc.ResetKillCooldown(false);
            if (!Utils.ShouldNotApplyAbilityCooldownAfterMeeting(pc)) pc.RpcResetAbilityCooldown();
            PetsHelper.RpcRemovePet(pc);
        }

        if (Options.RandomSpawn.GetBool() && Main.CurrentMap != MapNames.Airship)
        {
            var map = RandomSpawn.SpawnMap.GetSpawnMap();
            Main.EnumerateAlivePlayerControls().Do(player => map.RandomTeleport(player));
        }

        try
        {
            foreach ((byte id, UnityEngine.Vector2 pos) in Lazy.BeforeMeetingPositions)
            {
                PlayerControl pc = id.GetPlayer();
                if (!pc || !pc.IsAlive()) continue;

                pc.TP(pos);
            }
        }
        catch (Exception e) { Utils.ThrowException(e); }

        Lazy.BeforeMeetingPositions = [];

        FallFromLadder.Reset();
        Utils.CountAlivePlayers(true);
        
        if (decidedWinner)
        {
            GameEndChecker.ShouldNotCheck = false;
            GameEndChecker.CheckCustomEndCriteria();
        }

        if (!exiled) return;
        PlayerControl exiledPlayer = exiled.Object;

        LateTask.New(() =>
        {
            if (!GameStates.IsEnded && exiledPlayer)
            {
                exiledPlayer.RpcExileV2();
                Utils.AfterPlayerDeathTasks(exiledPlayer, true);
                if (exiledPlayer.IsAlive()) Main.PlayerStates[exiledPlayer.PlayerId].SetDead();
            }
        }, 3.5f, "AfterPlayerDeathTasks For Exiled Player");
    }

    public static void WrapUpFinalizer()
    {
        // Even if an exception occurs in WrapUpPostfix, this part will be executed reliably.

        if (AmongUsClient.Instance.AmHost)
        {
            Stopwatch = Stopwatch.StartNew();
            AirshipSpawnHold.Begin();

            LateTask.New(() =>
            {
                if (GameStates.IsEnded) return;
                AntiBlackout.RevertToActualRoleTypes();
            }, 2f, "Revert AntiBlackout Measures");

            // TOHK の AftermeetingFlash 方式: 暗転したまま会議を終えた
            // バニラクライアントに、リアクター desync フラッシュ (128→16) を撃って HUD を強制再構築させる。
            // AntiBlackout の役職 revert (2s) が落ち着いた後に発火する。
            // 【TOHK 統一 2026-07-17】初手会議限定 → TOHK と同じ毎会議後に拡大 (18:52 ゲームで
            // 2回目以降の会議明けに自動修復の機会が無かった実害を受けて)。
            if (Options.CurrentGameMode == CustomGameMode.Standard)
            {
                LateTask.New(() =>
                {
                    if (GameStates.IsEnded || GameStates.IsMeeting) return;

                    foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                    {
                        if (!pc || pc.IsModdedClient()) continue;
                        pc.ReactorFlash();
                    }
                }, 3f, "Aftermeeting Blackout Buster");
            }

            if (Options.EnableGameTimeLimit.GetBool() && !Options.GameTimeLimitRunsDuringMeetings.GetBool())
                Main.GameTimer.Start();
        }

        GameStates.AlreadyDied |= !Utils.IsAllAlive;
        RemoveDisableDevicesPatch.UpdateDisableDevices();
        DisableDevice.ResetTimeLimitForRound();
        SoundManager.Instance.ChangeAmbienceVolume(DataManager.Settings.Audio.AmbienceVolume);
        Logger.Info("Start task phase", "Phase");

        if (!AmongUsClient.Instance.AmHost || GameStates.IsEnded) return;

        bool showRemainingKillers = Options.EnableKillerLeftCommand.GetBool() && Options.ShowImpRemainOnEject.GetBool();
        bool ejectionNotify = CheckForEndVotingPatch.EjectionText != string.Empty;
        Logger.Msg($"Ejection Text: {CheckForEndVotingPatch.EjectionText}", "ExilePatch");

        if ((showRemainingKillers || ejectionNotify) && Options.CurrentGameMode == CustomGameMode.Standard)
        {
            string text = showRemainingKillers ? Utils.GetRemainingKillers(true) : string.Empty;
            string finalText = ejectionNotify ? "<#ffffff>" + CheckForEndVotingPatch.EjectionText.Trim() : text;
            if (Options.EnableGameTimeLimit.GetBool()) finalText += $"\n<#888888>{Options.GameTimeLimit.GetInt() - Main.GameTimer.Elapsed.TotalSeconds:N0}s {Translator.GetString("RemainingText.Suffix")}";

            if (!string.IsNullOrWhiteSpace(finalText))
                Main.EnumerateAlivePlayerControls().NotifyPlayers(finalText, 13f, setName: false, sendOption: ejectionNotify ? SendOption.None : SendOption.Reliable);
        }

        LateTask.New(() =>
        {
            if (ChatCommands.HasMessageDuringEjectionScreen)
                ChatManager.ClearChat(Main.CachedAlivePlayerControls());
        }, 3f, log: false);
    }

    public static void AfterMeetingTasks()
    {
        // 会議のあいだだけ配っていた木槌ボタン用 basis を元に戻す。下の勝者確定ガードより前に置くこと
        // — NoGameEnd が ON だと勝者が確定してもゲームは続くので、ここでガードに巻き込むと
        // その客だけ Judge の見た目のままラウンド終了まで取り残される (自己修復しない)。
        try { MeetingTargetPicker.AfterMeeting(); }
        catch (Exception e) { Utils.ThrowException(e); }

        // 会議明けスイープ窓の起点。外見の一斉入れ替えはこの窓を避ける必要がある。
        EndKnot.Modules.OutfitShuffle.OnAfterMeeting();

        if (CustomWinnerHolder.WinnerTeam != CustomWinner.Default || GameStates.IsEnded)
        {
            Stopwatch.Reset();
            return;
        }

        bool hasValue = false;
        CustomRpcSender sender = CustomRpcSender.Create("Exile AfterMeetingDeathPlayers", SendOption.Reliable);
        Main.AfterMeetingDeathPlayers.Keys.ToValidPlayers().Do(x => hasValue |= sender.RpcExileV2(x));
        sender.SendMessage(dispose: !hasValue);

        foreach ((byte id, PlayerState.DeathReason deathReason) in Main.AfterMeetingDeathPlayers)
        {
            var player = id.GetPlayer();
            var state = Main.PlayerStates[id];

            Logger.Info($"{Main.AllPlayerNames[id]} ({state.MainRole}) died with {deathReason}", "AfterMeetingDeath");

            state.deathReason = deathReason;
            state.SetDead();

            if (!player) continue;

            if (deathReason == PlayerState.DeathReason.Suicide)
                player.SetRealKiller(player, true);

            Utils.AfterPlayerDeathTasks(player);
        }

        Main.AfterMeetingDeathPlayers.Clear();

        Utils.AfterMeetingTasks();
        Utils.MarkEveryoneDirtySettings();
        Utils.CheckAndSetVentInteractions();

        Main.Instance.StartCoroutine(Utils.NotifyEveryoneAsync());

        // 生存数に応じた BGM (通常/クライマックス) をここで再評価する。MeetingHud.OnDestroy 側の
        // SetTaskBGM は追放カットシーンより前に走るため、追放者と AfterMeetingDeathPlayers がまだ
        // 生存扱いのまま数えられ、クライマックスの発火が1会議ぶん遅れる。上の SetDead() は
        // ForceRebuildCachesPlayerControls() を即呼ぶので、この時点の生存キャッシュは最新。
        BGMManager.SetTaskBGM();

        Stopwatch.Reset();
    }

    [HarmonyPatch(typeof(ExileController), nameof(ExileController.WrapUp))]
    private static class BaseExileControllerPatch
    {
        public static void Postfix(ExileController __instance)
        {
            if (Main.LIMap) return;
            
            try { WrapUpPostfix(__instance.initData.networkedPlayer); }
            finally { WrapUpFinalizer(); }
        }
    }

    [HarmonyPatch]
    static class AirshipExileControllerPatch
    {
        public static System.Reflection.MethodBase TargetMethod()
        {
            return Utils.GetStateMachineMoveNext<AirshipExileController>(nameof(AirshipExileController.WrapUpAndSpawn));
        }

        public static void Postfix(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase __instance, ref bool __result)
        {
            var wrapper = new StateMachineWrapper<AirshipExileController>(__instance);

            if (wrapper.State != 1 || !__result || Main.LIMap) return;

            try { WrapUpPostfix(wrapper.Instance.initData.networkedPlayer); }
            finally { WrapUpFinalizer(); }
        }
    }
}

[HarmonyPatch(typeof(PbExileController), nameof(PbExileController.PlayerSpin))]
internal static class PolusExileHatFixPatch
{
    public static void Prefix(PbExileController __instance)
    {
        __instance.Player.cosmetics.hat.transform.localPosition = new(-0.2f, 0.6f, 1.1f);
    }
}