using System;
using System.Collections.Generic;
using System.Linq;
using AmongUs.Data;
using AmongUs.GameOptions;
using Assets.CoreScripts;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using EndKnot.Gamemodes;
using EndKnot.Modules;
using EndKnot.Patches;
using EndKnot.Roles;
using HarmonyLib;
using Hazel;
using Il2CppSystem.Collections;
using InnerNet;
using UnityEngine;
using UnityEngine.UI;
using static EndKnot.Modules.CustomRoleSelector;
using static EndKnot.Translator;
using DateTime = Il2CppSystem.DateTime;
using Exception = System.Exception;

namespace EndKnot;

[HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.CoStartGame))]
internal static class ChangeRoleSettings
{
    public static bool BlockPopulateSkins;

    // 前の試合の GameData は破棄されても DisconnectHandlers から外されず、試合ごとに 1 個ずつ残って
    // その先の il2cpp オブジェクトを握り続ける (2026-10-14 実測: 同じロビーで 8 試合回すと 9 個)。
    // 試合開始の時点の GameData.Instance はロビーから持ち越す今の物なので、それ以外を外す。
    // 破棄済みの殻は TryCast<GameData> が通らないので型名で見る。
    private static void PruneStaleGameDataHandlers(AmongUsClient client)
    {
        try
        {
            if (!GameData.Instance) return;

            var handlers = client.DisconnectHandlers;
            IntPtr current = GameData.Instance.Pointer;

            int removed = 0;

            for (int i = handlers.Count - 1; i >= 0; i--)
            {
                var handler = handlers[i];
                if (handler == null || handler.Pointer == current) continue;

                if (handler.TryCast<Il2CppSystem.Object>()?.GetIl2CppType().Name == nameof(GameData))
                {
                    handlers.RemoveAt(i);
                    removed++;
                }
            }

            Modules.HealthLog.Note($"GDPRUNE removed={removed} left={handlers.Count} host={(client.AmHost ? 1 : 0)}");
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    public static bool Prefix(AmongUsClient __instance, ref IEnumerator __result)
    {
        // オンラインでは下のガードで vanilla CoStartGame に流れるため、ローディング動画の
        // 表示はガードより前に置く (Show は内部で HudManager 不在時 no-op)。
        //
        // 挟み撃ち計器: ゲーム開始窓の 1.4s 級無帰属ストールがどの区間で起きるかを、
        // Health.log の行順で括る。オンラインではここ〜StartGameHost 入口の間が vanilla CoStartGame
        // (フェード / コスメ整理 / FindObjectOfType / GameStartManager 破棄 — mod からは触れない区間)。
        // HITCH 行は長フレームの末尾で書かれるので、GSMARK 2 本の間に HITCH が挟まればその区間が犯人。
        // 区間長の判定は rt (Time.realtimeSinceStartup, ms 分解能) の差分で行う — t は秒分解能で ±1s、
        // HITCH はレート制限 (5行/10s) に食われて開始窓で欠けることがある (どちらも実測)。
        Modules.HealthLog.NoteOp("GameStartVideoShow");
        Modules.HealthLog.Note($"GSMARK videoShow t={Utils.TimeStamp} rt={Time.realtimeSinceStartup:F3}");
        EndKnot.Modules.Media.LoadingScreenVideo.Show();
        PruneStaleGameDataHandlers(__instance);

        if (!GameStates.IsLocalGame || !HudManager.InstanceExists) return true;

        __result = CoStartGame().WrapToIl2Cpp();
        return false;

        IEnumerator<object> CoStartGame()
        {
            if (HudManager.Instance.GameMenu.IsOpen)
                HudManager.Instance.GameMenu.Close();

            UnityTelemetry.Instance.Init();
            __instance.logger.Info("Received game start: " + __instance.AmHost);
            yield return null;

            while (!HudManager.InstanceExists)
                yield return null;

            while (!PlayerControl.LocalPlayer)
                yield return null;

            PlayerControl.LocalPlayer.moveable = false;
            PlayerControl.LocalPlayer.MyPhysics.inputHandler.enabled = true;
            var objectOfType1 = Object.FindObjectOfType<PlayerCustomizationMenu>();

            if (objectOfType1)
                objectOfType1.Close(false);

            var objectOfType2 = Object.FindObjectOfType<GameSettingMenu>();

            if (objectOfType2)
                objectOfType2.Close();

            if (GameStartManager.InstanceExists)
            {
                __instance.DisconnectHandlers.Remove(GameStartManager.Instance.CastFast<IDisconnectHandler>());
                Object.Destroy(GameStartManager.Instance.gameObject);
            }

            if (LobbyInfoPane.InstanceExists)
                Object.Destroy(LobbyInfoPane.Instance.gameObject);

            if (DiscordManager.InstanceExists)
                DiscordManager.Instance.SetPlayingGame();

            if (!string.IsNullOrEmpty(DataManager.Player.Store.ActiveCosmicube))
                AmongUsClient.Instance.SetActivePodType(CosmicubeManager.Instance.GetCubeDataByID(DataManager.Player.Store.ActiveCosmicube).podId);
            else
            {
                PlayerStorageManager.CloudPlayerPrefs playerPrefs = PlayerStorageManager.Instance.PlayerPrefs;
                AmongUsClient.Instance.SetActivePodType(playerPrefs.ActivePodType);
            }

            FriendsListManager.Instance.ConfirmationScreen.Cancel();
            FriendsListManager.Instance.Ui.Close(true);
            FriendsListManager.Instance.ReparentUI();

            try { CosmeticsCache.ClearUnusedCosmetics(); }
            catch (Exception e) { Utils.ThrowException(e); }

            yield return HudManager.Instance.CoFadeFullScreen(Color.clear, Color.black);
            // バニラはここで途中抜けの罰点を 1 加算し、試合を最後まで終えた時に戻す。ホストの再起動や
            // ゲームの強制終了でも加算分が残り、次の起動で参加制限 (BanMinutesLeft) が掛かるので、加算せずに 0 へ戻す
            // (溜まっていた分もここで消える)。
            DataManager.Player.Ban.BanPoints = 0f;
            DataManager.Player.Ban.PreviousGameStartDate = DateTime.UtcNow;
            DataManager.Player.Save();

            if (__instance.AmHost)
                yield return __instance.CoStartGameHost();
            else
            {
                yield return __instance.CoStartGameClient();

                if (__instance.AmHost)
                    yield return __instance.CoStartGameHost();
            }

            for (var index = 0; index < GameData.Instance.PlayerCount; ++index)
            {
                PlayerControl player = GameData.Instance.AllPlayers[index].Object;

                if (player)
                {
                    player.moveable = true;
                    player.NetTransform.enabled = true;
                    player.MyPhysics.enabled = true;
                    player.MyPhysics.Awake();
                    player.MyPhysics.ResetMoveState();
                    player.Collider.enabled = true;
                    ShipStatus.Instance.SpawnPlayer(player, GameData.Instance.PlayerCount, true);
                }
            }

            FriendsListManager.Instance.UpdateFriendsDataWithPlayers(GameData.Instance.AllPlayers);
            GameData.TimeGameStarted = Time.realtimeSinceStartup;
            int map = Mathf.Clamp(GameOptionsManager.Instance.CurrentGameOptions.MapId, 0, Constants.MapNames.Length - 1);
            string gameName = GameCode.IntToGameName(AmongUsClient.Instance.GameId);
            DebugAnalytics.Instance.Analytics.StartGame(PlayerControl.LocalPlayer.Data, GameData.Instance.PlayerCount, GameOptionsManager.Instance.CurrentGameOptions.NumImpostors, AmongUsClient.Instance.NetworkMode, (MapNames)map, GameOptionsManager.Instance.CurrentGameOptions.GameMode, gameName, ServerManager.Instance.CurrentRegion.Name, GameOptionsManager.Instance.CurrentGameOptions, GameData.Instance.AllPlayers);

            try
            {
                UnityTelemetry.Instance.StartGame(AmongUsClient.Instance.AmHost, GameData.Instance.PlayerCount, GameOptionsManager.Instance.CurrentGameOptions.NumImpostors, AmongUsClient.Instance.NetworkMode, DataManager.Player.Stats.GetStat(StatID.GamesAsImpostor), DataManager.Player.Stats.GetStat(StatID.GamesStarted), DataManager.Player.Stats.GetStat(StatID.CrewmateStreak));
                NetworkedPlayerInfo.PlayerOutfit defaultOutfit = PlayerControl.LocalPlayer.Data.DefaultOutfit;
                UnityTelemetry.Instance.StartGameCosmetics(defaultOutfit.ColorId, defaultOutfit.HatId, defaultOutfit.SkinId, defaultOutfit.PetId, defaultOutfit.VisorId, defaultOutfit.NamePlateId);
            }
            catch { }

            GameDebugCommands.AddCommands();
        }
    }

    public static void Postfix(AmongUsClient __instance)
    {
        try { LobbySharingAPI.NotifyLobbyStatusChanged(LobbyStatus.In_Game); }
        catch (Exception e) { Utils.ThrowException(e); }

        SetUpRoleTextPatch.IsInIntro = true;

        Main.OverrideWelcomeMsg = string.Empty;

        try
        {
            if (Options.CurrentGameMode is CustomGameMode.BedWars or CustomGameMode.Snowdown)
                Options.UsePets.SetValue(1);
        }
        catch (Exception e) { Utils.ThrowException(e); }

        try
        {
            new[]
            {
                RoleTypes.GuardianAngel,
                RoleTypes.Scientist,
                RoleTypes.Engineer,
                RoleTypes.Shapeshifter,
                RoleTypes.Noisemaker,
                RoleTypes.Phantom,
                RoleTypes.Tracker,
                RoleTypes.Detective,
                RoleTypes.Viper,
                RoleTypes.SpiritGuide
            }.Do(x => Main.NormalOptions.roleOptions.SetRoleRate(x, 0, 0));

            if (Main.NormalOptions.MapId > 5 && !(Main.NormalOptions.MapId == 6 && SubmergedCompatibility.Loaded))
            {
                Logger.SendInGame(GetString("UnsupportedMap"), Color.red);
                ErrorText.Instance.AddError(ErrorCode.UnsupportedMap);
            }

            Main.GameEndDueToTimer = false;

            try
            {
                Main.AllRoleClasses.ForEach(x =>
                {
                    try { x.Init(); }
                    catch (Exception e) { Utils.ThrowException(e); }
                });
            }
            catch (Exception e) { Utils.ThrowException(e); }

            foreach (PlayerControl pc in Main.EnumeratePlayerControls())
            {
                if (pc.Data == null || !pc.Data.IsDead) continue;
                pc.Data.IsDead = false;
                pc.Data.SetDirtyBit(0b_1u << pc.PlayerId);
            }

            __instance.SendAllStreamedObjects();
            Main.LobbyDead.Clear();
            Main.LobbyKillers.Clear();

            Main.PlayerStates = [];

            Main.AbilityUseLimit = [];

            Main.HasJustStarted = true;

            EndKnot.Modules.Audience.AudienceManager.ResetForNewGame();
            EndKnot.Modules.Audience.AudienceInterventions.ResetForNewGame();
            EndKnot.Modules.OutfitShuffle.OnGameStart();
            EndKnot.Modules.Companion.CompanionEventEmitter.ResetForNewGame();

            Main.AllPlayerKillCooldown = [];
            Main.AllPlayerSpeed = [];
            Main.KillTimers = [];
            KillCooldownStarter.ResetForNewGame();
            AirshipSpawnHold.Reset();
            PhantomRolePatch.ResetForNewGame();
            CnoShapeshiftedOutfit.ResetForNewGame();
            Main.SleuthMsgs = [];
            Main.SuperStarDead = [];
            Main.KilledDiseased = [];
            Main.KilledAntidote = [];
            Main.BaitAlive = [];
            Main.DontCancelVoteList = [];
            Main.LastEnteredVent = [];
            Main.LastEnteredVentLocation = [];
            Main.AfterMeetingDeathPlayers = [];
            Main.ResetCamPlayerList = [];
            Main.ClientIdList = [];
            Main.CheckShapeshift = [];
            Main.ShapeshiftTarget = [];
            Main.ShapeshiftIsAnimated = [];
            Main.LoversPlayers = [];
            Lovers.ResetPairs();
            Main.DiedThisRound = [];
            Main.GuesserGuessed = [];
            Main.GuesserGuessedMeeting = [];
            Main.ShieldPlayer = Options.ShieldPersonDiedFirst.GetBool() ? Main.FirstDied : string.Empty;
            Main.FirstDied = string.Empty;
            Main.MadmateNum = 0;

            Mayor.MayorUsedButtonCount = [];
            Paranoid.ParaUsedButtonCount = [];
            Vector.VectorVentCount = [];
            Cleaner.CleanerBodies = [];
            Virus.InfectedBodies = [];
            Workaholic.WorkaholicAlive = [];
            Virus.VirusNotify = [];
            Veteran.VeteranInProtect = [];
            Grenadier.GrenadierBlinding = [];
            SecurityGuard.BlockSabo = [];
            Ventguard.BlockedVents = [];
            Grenadier.MadGrenadierBlinding = [];
            Overkiller.OverkillerDeadPlayerList = [];
            Warlock.WarlockTimer = [];
            Arsonist.IsDoused = [];
            Revolutionist.IsDraw = [];
            Investigator.IsRevealed = [];
            Arsonist.ArsonistTimer = [];
            Revolutionist.RevolutionistTimer = [];
            Revolutionist.RevolutionistStart = [];
            Revolutionist.RevolutionistLastTime = [];
            Revolutionist.RevolutionistCountdown = [];
            Investigator.InvestigatorTimer = [];
            Warlock.CursedPlayers = [];
            Nemesis.NemesisRevenged = [];
            Warlock.IsCurseAndKill = [];
            Warlock.IsCursed = false;
            Forensic.ForensicNotify = [];
            Provocateur.Provoked = [];
            Crusader.ForCrusade = [];
            Godfather.GodfatherTarget = byte.MaxValue;
            Crewpostor.TasksDone = [];
            Messenger.Sent = [];
            Lazy.BeforeMeetingPositions = [];
            Introvert.TeleportAwayDelays = [];
            Onbound.NumBlocked = [];
            Blessed.ShieldActive = [];
            Talkative.NumMessagesThisMeeting = [];

            try
            {
                SabotageMapPatch.TimerTexts.Values.DoIf(x => x, x => Object.Destroy(x.gameObject));
                MapRoomDoorsUpdatePatch.DoorTimerTexts.Values.DoIf(x => x, x => Object.Destroy(x.gameObject));
            }
            catch (Exception e) { Utils.ThrowException(e); }

            try
            {
                // ロビーと試合は同じシーンなので、ロビーに置いた死体 (装飾の LobbyCorpses / ロビーキル) は
                // ゲームが始まっても実体が残る。残ったまま最初の会議に入ると、その死体の親 PlayerId が
                // 「通報済み」に流し込まれ、その人が本当に死んだときの死体が試合中ずっと通報できなくなる。
                // 始まったばかりのゲームに正当な死体は 1 体も無いので、ここで全部片付ける。
                // このメソッドはモッドを入れている客でも走るので、客側の残骸も同時に消える。
                foreach (DeadBody body in Object.FindObjectsOfType<DeadBody>())
                    if (body)
                        Object.Destroy(body.gameObject);
            }
            catch (Exception e) { Utils.ThrowException(e); }
            
            SabotageMapPatch.TimerTexts = [];
            MapRoomDoorsUpdatePatch.DoorTimerTexts = [];
            MapRoomDoorsUpdatePatch.ResetDoorCache();
            ReportDeadBodyPatch.CanReport = [];
            ReportDeadBodyPatch.WaitReport.Clear(); // 退出済みプレイヤーの残骸エントリ (NetworkedPlayerInfo の吊り元) を落とす。在籍者分は下で再作成される
            ReportDeadBodyPatch.AlreadyReportedBodies = [];
            ReportDeadBodyPatch.DummyCorpseBodyIds = [];
            ReportDeadBodyPatch.BorrowedParentBodyIds = [];

            GuessManager.Guessers = [];
            ChatCommands.VotedToStart = [];

            Options.UsedButtonCount = 0;

            ChatCommands.Spectators.UnionWith(ChatCommands.ForcedSpectators);
            ChatCommands.ForcedSpectators.Clear();
            ChatCommands.LastSpectators.Clear();
            ChatCommands.LastSpectators.UnionWith(ChatCommands.Spectators);

            RPCHandlerPatch.RemoveExpiredWhiteList();
            
            LobbyViewSettingsPanePatch.ClearReferences();

            try
            {
                (OptionItem MinSetting, OptionItem MaxSetting) impLimits = Options.FactionMinMaxSettings[Team.Impostor];
                // Min > Max の設定 (ホストが Min を先に上げた等) で Next が ArgumentException を投げ、
                // catch に落ちて NumImpostors が更新されず vanilla 値 (=1) のまま開始する事故のクランプ。
                int impMin = impLimits.MinSetting.GetInt();
                int impMax = Math.Max(impLimits.MaxSetting.GetInt(), impMin);
                int optImpNum = IRandom.Instance.Next(impMin, impMax + 1);
                if (GameStates.CurrentServerType == GameStates.ServerType.Vanilla) optImpNum = Math.Clamp(optImpNum, 1, 3);
                GameOptionsManager.Instance.currentNormalGameOptions.NumImpostors = optImpNum;
                GameOptionsManager.Instance.CurrentGameOptions.SetInt(Int32OptionNames.NumImpostors, optImpNum);
            }
            catch (Exception e) { Utils.ThrowException(e); }

            GameOptionsManager.Instance.currentNormalGameOptions.ConfirmImpostor = false;
            Main.RealOptionsData = new(GameOptionsManager.Instance.CurrentGameOptions);

            Main.IntroDestroyed = false;
            ShipStatusBeginPatch.RolesIsAssigned = false;
            GameEndChecker.Ended = false;
            ReportDeadBodyPatch.MeetingStarted = false;

            ShipStatusFixedUpdatePatch.ClosestVent = [];
            ShipStatusFixedUpdatePatch.CanUseClosestVent = [];

            RandomSpawn.CustomNetworkTransformHandleRpcPatch.HasSpawned = [];
            CovenBase.CovenMeetingStartPatch.MeetingNum = 0;

            AttackDefense.ResetBlockedAttackerThrottle();
            AFKDetector.ShieldedPlayers.Clear();
            Main.Invisible.Clear();
            ChatCommands.MutedPlayers.Clear();
            ExtendedPlayerControl.TempExiled.Clear();
            Utils.CachedRoleSettings.Clear();
            MeetingTargetPicker.Reset();

            MeetingTimeManager.Init();
            Main.DefaultCrewmateVision = Main.RealOptionsData.GetFloat(FloatOptionNames.CrewLightMod);
            Main.DefaultImpostorVision = Main.RealOptionsData.GetFloat(FloatOptionNames.ImpostorLightMod);

            Main.LastNotifyNames = [];
            Main.LastSentClampedNames = [];
            Main.NumEmergencyMeetingsUsed = [];

            CheckForEndVotingPatch.EjectionText = string.Empty;

            Arsonist.CurrentDousingTarget = byte.MaxValue;
            Revolutionist.CurrentDrawTarget = byte.MaxValue;
            Main.PlayerColors = [];

            RPC.SyncAllPlayerNames();
            RPC.SyncAllClientRealNames();

            Camouflage.BlockCamouflage = false;
            Camouflage.Init();
            SeekerBody.Init();
            SeerCamouflage.Init();
            Flashlight.Init();
            
            RoleResult = [];

            foreach (PlayerControl pc in Main.EnumeratePlayerControls())
            {
                foreach (PlayerControl seer in Main.EnumeratePlayerControls())
                {
                    (byte, byte) pair = (pc.PlayerId, seer.PlayerId);
                    Main.LastNotifyNames[pair] = pc.name;
                }
                
                int colorId = pc.Data.DefaultOutfit.ColorId;
                if (AmongUsClient.Instance.AmHost && Options.FormatNameMode.GetInt() == 1)
                {
                    string colorName = Palette.GetColorName(colorId);
                    string formattedColorName = char.ToUpper(colorName[0]) + colorName[1..].ToLower();
                    pc.RpcSetName(formattedColorName);
                }

                Main.PlayerStates[pc.PlayerId] = new(pc.PlayerId);
                Main.AllPlayerSpeed[pc.PlayerId] = Main.RealOptionsData.GetFloat(FloatOptionNames.PlayerSpeedMod);
                Main.AllPlayerKillCooldown[pc.PlayerId] = Options.DefaultKillCooldown + Main.CurrentMap switch
                {
                    MapNames.Polus => Options.ExtraKillCooldownOnPolus.GetFloat(),
                    MapNames.Airship => Options.ExtraKillCooldownOnAirship.GetFloat(),
                    MapNames.Fungle => Options.ExtraKillCooldownOnFungle.GetFloat(),
                    _ => 0f
                };
                Main.NumEmergencyMeetingsUsed[pc.PlayerId] = 0;
                ReportDeadBodyPatch.CanReport[pc.PlayerId] = true;
                ReportDeadBodyPatch.WaitReport[pc.PlayerId] = [];
                RoleResult[pc.PlayerId] = CustomRoles.NotAssigned;
                pc.cosmetics.nameText.text = pc.name;
                RandomSpawn.CustomNetworkTransformHandleRpcPatch.HasSpawned.Clear();
                NetworkedPlayerInfo.PlayerOutfit outfit = pc.Data.DefaultOutfit;
                Camouflage.PlayerSkins[pc.PlayerId] = new NetworkedPlayerInfo.PlayerOutfit().Set(Main.AllPlayerNames.GetValueOrDefault(pc.PlayerId, outfit.PlayerName), outfit.ColorId, outfit.HatId, outfit.SkinId, outfit.VisorId, outfit.PetId, outfit.NamePlateId);
                Main.ClientIdList.Add(pc.OwnerId);

                try { Main.PlayerColors[pc.PlayerId] = Palette.PlayerColors[colorId]; }
                catch (Exception e) { Utils.ThrowException(e); }
            }

            Main.VisibleTasksCount = true;

            if (__instance.AmHost)
            {
                RPC.SyncCustomSettingsRPC();
            }

            FallFromLadder.Reset();
            CustomSabotage.Reset();

            try
            {
                LastImpostor.Init();
                TargetArrow.Init();
                LocateArrow.Init();
                DoubleTrigger.Init();
                Workhorse.Init();
                Damocles.Initialize();
                Shibboleth.Init();
                Stressed.Init();
                Asthmatic.Init();
                Transfer.Init();
                DoubleShot.Init();
                Circumvent.Init();
                Commited.Init();
            }
            catch (Exception ex) { Logger.Exception(ex, "Init Roles"); }

            try
            {
                SoloPVP.Init();
                FreeForAll.Init();
                StopAndGo.Init();
                HotPotato.Init();
                CustomHnS.Init();
                Speedrun.Init();
            }
            catch (Exception e) { Utils.ThrowException(e); }

            try
            {
                CustomWinnerHolder.Reset();
                AntiBlackout.Reset();
                NameNotifyManager.Reset();
                SabotageSystemTypeUpdateSystemPatch.Initialize();
                DoorsReset.Initialize();
                GhostRolesManager.Initialize();
                RoleBlockManager.Reset();
                ChatManager.ResetHistory();
                EndKnot.Modules.VoiceVox.VoiceVoxManager.Reset();
                PerSecondUpdateScheduler.Reset();
                WordLimit.Reset();
                ComingOut.Reset();
            }
            catch (Exception e) { Utils.ThrowException(e); }
            
            CustomNetObject.Reset();

            IRandom.SetInstanceById(Options.RoleAssigningAlgorithm.GetValue());

            MeetingStates.MeetingNum = 0;
            MeetingHeader.Reset();
            MeetingStates.MeetingCalled = false;
            MeetingStates.FirstMeeting = true;
            // 全ゲームモード共通のリセット必須 — StartGate (Standard+FTM 限定) だけに任せると
            // 前ゲームの RescueTargets が非FTMゲームの会議明けに誤射する (ClientEntryProbe.Reset 参照)
            ClientEntryProbe.Reset();
            GameStates.AlreadyDied = false;

            Main.Instance.StartCoroutine(PopulateSkinItems());

            // ゲーム終了/会議終了と同じ強制GC三連打 (フレームストール源・回収実績ほぼゼロ) — 既定OFF
            if (Main.EnableAggressiveGcCleanup.Value)
            {
                GC.Collect();
                Resources.UnloadUnusedAssets();
                GC.Collect();
            }
        }
        catch (Exception ex)
        {
            Utils.ErrorEnd("Change Role Setting Postfix");
            Utils.ThrowException(ex);
        }

        return;

        System.Collections.IEnumerator PopulateSkinItems()
        {
            while (!ShipStatus.Instance) yield return null;
            BlockPopulateSkins = false;
            LateTask.New(() => BlockPopulateSkins = true, 0.5f, log: false);
            yield return ShipStatus.Instance.CosmeticsCache.PopulateFromPlayers();
        }
    }
}

[HarmonyPatch(typeof(CosmeticsCache), nameof(CosmeticsCache.PopulateFromPlayers))]
internal static class BlockPopulateFromPlayersPatch
{
    public static bool Prefix()
    {
        return !ChangeRoleSettings.BlockPopulateSkins;
    }
}

[HarmonyPatch]
internal static class StartGameHostPatch
{
    private static AmongUsClient AUClient;

    public static readonly Dictionary<CustomRoles, List<byte>> BasisChangingAddons = [];
    private static Dictionary<RoleTypes, int> RoleTypeNums = [];

    private static RoleOptionsCollectionV12 RoleOpt => Main.NormalOptions.roleOptions;

    private static void UpdateRoleTypeNums()
    {
        RoleTypeNums = new()
        {
            { RoleTypes.Scientist, AddScientistNum },
            { RoleTypes.Engineer, AddEngineerNum },
            { RoleTypes.Shapeshifter, AddShapeshifterNum },
            { RoleTypes.Noisemaker, AddNoisemakerNum },
            { RoleTypes.Phantom, AddPhantomNum },
            { RoleTypes.Tracker, AddTrackerNum },
            { RoleTypes.Detective, AddDetectiveNum },
            { RoleTypes.Viper, AddViperNum }
        };
    }

    private static System.Collections.IEnumerator WaitAndSmoothlyUpdate(this LoadingBarManager loadingBarManager, float startPercent, float targetPercent, float duration, string loadingText)
    {
        float startTime = Time.time;

        while (Time.time - startTime < duration)
        {
            float t = (Time.time - startTime) / duration;
            float newPercent = Mathf.Lerp(startPercent, targetPercent, t);

            try
            {
                loadingBarManager.SetLoadingPercent(newPercent, StringNames.LoadingBarGameStart);
                loadingBarManager.loadingBar.loadingText.text = loadingText;
            }
            catch (Exception e) { Utils.ThrowException(e); }

            yield return null;
        }

        try
        {
            loadingBarManager.SetLoadingPercent(targetPercent, StringNames.LoadingBarGameStart);
            loadingBarManager.loadingBar.loadingText.text = loadingText;
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.CoStartGameHost))]
    [HarmonyPrefix]
    public static bool CoStartGameHost_Prefix(AmongUsClient __instance, ref IEnumerator __result)
    {
        AUClient = __instance;
        __result = StartGameHost().WrapToIl2Cpp();
        return false;
    }

    private static System.Collections.IEnumerator StartGameHost()
    {
        // 公式鯖の「開始から約 28 秒を過ぎて届いた開始のデータは Hacking」の起点。下の客の待ちで使う
        DateTime gameStartAt = DateTime.Now;
        // 挟み撃ち計器: videoShow〜ここ = vanilla CoStartGame 区間。行順で括り、区間長は rt 差分で測る。
        Modules.HealthLog.NoteOp("GameStartHostEnter");
        Modules.HealthLog.Note($"GSMARK hostEnter t={Utils.TimeStamp} rt={Time.realtimeSinceStartup:F3}");

        // Close the settings / customization menus if the host started the game with one still open. The
        // custom CoStartGame path closes them (see ChangeRoleSettings) only for local games — its early
        // return skips that for ONLINE hosts, so without this the settings menu's whole UI subtree
        // (game-mode buttons + every option row's TMP mesh) is never handed back to the DontDestroyOnLoad
        // cache root, leaking into the game / results screen and ballooning object & material counts.
        // For local games these are already closed before CoStartGameHost runs, so this is a null no-op.
        try
        {
            var customizationMenu = Object.FindObjectOfType<PlayerCustomizationMenu>();
            if (customizationMenu) customizationMenu.Close(false);

            var settingMenu = Object.FindObjectOfType<GameSettingMenu>();
            if (settingMenu) settingMenu.Close();
        }
        catch (Exception e) { Utils.ThrowException(e); }

        // Restore the host's clean name for the game. Use TryGetValue (not the [0] indexer) and skip on a
        // missing/empty entry so we never broadcast a null/empty name at game start — which would carry the
        // blank-host-name bug into the round and can black-screen vanilla clients.
        try
        {
            if (Main.AllPlayerNames.TryGetValue(PlayerControl.LocalPlayer.PlayerId, out string hostName) && !string.IsNullOrEmpty(hostName))
                PlayerControl.LocalPlayer.RpcSetName(hostName);
        }
        catch (Exception e) { Utils.ThrowException(e); }
        
        string loadingTextText1 = GetString("LoadingBarText.1");
        LoadingBarManager loadingBarManager = LoadingBarManager.Instance;

        // 開始窓の帰属計器: 1秒級の大ストールがこのフレーム (メニュー Close 〜ローディングバー設定、
        // GameObject.Find のシーングラフ全走査 2 本を含む) に落ちているかを HITCH の lastOp で判定する。
        // 名前が出なければ、この区間の外 (エンジン側のフレーム仕事) が犯人ということになる。
        Modules.HealthLog.NoteOp("GameStartLoadingBar");
        Modules.HealthLog.Note($"GSMARK loadingBar t={Utils.TimeStamp} rt={Time.realtimeSinceStartup:F3}");

        try
        {
            loadingBarManager.ToggleLoadingBar(true);
            loadingBarManager.SetLoadingPercent(0f, StringNames.LoadingBarGameStart);
            loadingBarManager.loadingBar.loadingText.DestroyTranslator();
            loadingBarManager.loadingBar.loadingText.text = loadingTextText1;

            // ローディング動画に切り替えたため、バー上のロゴは表示しない (Canvas overlay は動画より前面に描画される)。
            var loadingBarLogo = GameObject.Find("Loading Bar Manager/Loading Bar/Canvas/Logo");
            if (loadingBarLogo) loadingBarLogo.SetActive(false);

            var fillImage = GameObject.Find("Loading Bar Manager/Loading Bar/Canvas/Bar/Fill")?.GetComponent<Image>();
            if (fillImage) fillImage.color = new Color(0f, 0.647f, 1f, 1f);
        }
        catch (Exception e) { Utils.ThrowException(e); }

        // ローディングバーの描画を 1 フレーム待つ (同期のまま GC を打つとバー表示前に止まってしまう)。
        yield return null;

        // 設定 UI キャッシュ (~1万GO / Boehm 100MB級) はメニューを開けない試合中は死荷重で、全 GC の
        // stop-the-world マークとシーン遷移の暗黙アセット走査を試合の間じゅう延ばす。開始が確定した
        // ここで破棄し、ロード画面に回収を隠す (次のロビーでのオープン時に遅延再ビルド)。
        // ⚠️ 上の Close() と同一フレームで呼ぶと GameSettingMenu.Instance がまだ生きていて (OnDestroy は
        // フレーム末発火) purge が自衛ガードで無音スキップされる — 必ず 1 フレーム空けてから呼ぶこと。
        GameSettingMenuPatch.PurgeUiCache("gamestart");

        // gamestart の purge は Destroy を数フレームに分散する (1 フレームに全root を落とすと ~300ms の
        // 単発フリーズになる)。分散が終わってからフル GC を先撃ちし、purge 分もまとめて回収する。
        // 直後の ship 生成 + 役職選出の大量アロケーションを掃除済みヒープで走らせる (詳細は GcPrepass)。
        yield return null;

        // このコルーチンは CoStartGameHost 本体の置き換えなので、ここで無条件に待つとフラグ固着 =
        // 全員のゲーム開始が永久停止になる。通常は ~5 フレームで終わる分散に対し 120 フレームを
        // 上限とし、超えたら GC 先撃ちを諦めて開始シーケンスを優先する。
        for (var purgeWaitFrames = 0; GameSettingMenuPatch.UiCachePurgeInFlight; purgeWaitFrames++)
        {
            if (purgeWaitFrames >= 120)
            {
                Logger.Warn("UI cache spread-destroy did not finish in 120 frames — proceeding with game start", "MenuLeak");
                break;
            }

            yield return null;
        }

        GcPrepass.Collect("loading");

        if (LobbyBehaviour.Instance)
        {
            MessageWriter writer = MessageWriter.Get(SendOption.Reliable);
            writer.StartMessage(5);
            writer.Write(AUClient.GameId);
            writer.StartMessage(5);
            writer.WritePacked(LobbyBehaviour.Instance.NetId);
            writer.EndMessage();
            writer.EndMessage();
            AUClient.SendOrDisconnect(writer);
            writer.Recycle();
            AUClient.RemoveNetObject(LobbyBehaviour.Instance);
            Object.Destroy(LobbyBehaviour.Instance.gameObject);
        }
        else
        {
            Logger.Fatal($"LobbyBehaviour.Instance is null in {nameof(StartGameHostPatch)}.{nameof(StartGameHost)}", "StartGameHost");
        }

        // 開始完了を意図的に遅らせる実験アーム (/nest hold <sec>)。既定 0 = 無効。
        // マシン高負荷で ship の非同期ロードが飢餓したときと同じワイヤ形 — ロビー despawn の直後から
        // ホストが無送信のまま N 秒沈黙し、そのあとで ship spawn が届く — を任意の N で再現する。
        // 「ホストが開始後 ~50 秒ゲームデータを送らないと切られる」のか「客が落ちた後に届いた spawn が
        // 弾かれる」のかは、自然発生の標本では同時に動いてしまい分離できない。
        if (ChatCommands.StartHoldSeconds > 0f)
        {
            float holdSec = ChatCommands.StartHoldSeconds;
            ChatCommands.StartHoldSeconds = 0f; // 1 回で使い切る (残留で次のゲームを壊さない)
            float holdStart = Time.realtimeSinceStartup;
            float nextHoldNoteAt = holdStart + 5f;
            Logger.Warn($"NEST hold: delaying ship spawn by {holdSec}s", "StartGameHost");
            Modules.HealthLog.NoteAnom($"NEST hold start sec={holdSec} t={Utils.TimeStamp} rt={holdStart:F3}");

            while (Time.realtimeSinceStartup - holdStart < holdSec)
            {
                if (Time.realtimeSinceStartup >= nextHoldNoteAt)
                {
                    var heldSec = (int)(Time.realtimeSinceStartup - holdStart);
                    Modules.HealthLog.NoteAnom($"NEST hold elapsedSec={heldSec} t={Utils.TimeStamp} connected={AUClient.connection != null}");
                    nextHoldNoteAt += 5f;
                }

                yield return null;
            }

            Modules.HealthLog.NoteAnom($"NEST hold end sec={holdSec} t={Utils.TimeStamp} — ship spawn resumes now");
        }

        if (!ShipStatus.Instance)
        {
            int index = Mathf.Clamp(GameOptionsManager.Instance.CurrentGameOptions.MapId, 0, Constants.MapNames.Length - 1);

            // マシン高負荷時にこの非同期ロードが 45〜50 秒
            // 飢餓し、バニラ客は ~20 秒で自主退出・公式鯖は開始 ~51 秒でホストを Hacking キックする。
            // Unity の非同期ロード統合予算は backgroundLoadingPriority に従う (既定 BelowNormal ≒ 2ms/frame) ため、
            // fps が落ちるほどロードが進まなくなる悪循環になる — ship ロード中だけ High (≒50ms/frame) へ引き上げる。
            // エンジンコードを削ったプレイヤー (Android) には backgroundLoadingPriority の実装が無いので触らない。
#if !ANDROID
            UnityEngine.ThreadPriority prevLoadingPriority = Application.backgroundLoadingPriority;
            Application.backgroundLoadingPriority = UnityEngine.ThreadPriority.High;
#endif
            float shipLoadStartRealtime = Time.realtimeSinceStartup;
            float nextShipLoadWarnAt = shipLoadStartRealtime + 5f;

            AUClient.ShipLoadingAsyncHandle = AUClient.ShipPrefabs[index].InstantiateAsync();

            while (!AUClient.ShipLoadingAsyncHandle.IsDone)
            {
                float progress = AUClient.ShipLoadingAsyncHandle.PercentComplete;
                float displayPercent = Mathf.Lerp(0f, 10f, progress);
                loadingBarManager.SetLoadingPercent(displayPercent, StringNames.LoadingBarGameStart);
                loadingBarManager.loadingBar.loadingText.text = loadingTextText1;

                // 飢餓の帰属計器: 5 秒を超えたら 5 秒毎に進捗を記録する (健全時は ~1-2 秒で完了するので無音)。
                if (Time.realtimeSinceStartup >= nextShipLoadWarnAt)
                {
                    int elapsedSec = (int)(Time.realtimeSinceStartup - shipLoadStartRealtime);
                    Logger.Warn($"Ship InstantiateAsync slow: elapsed={elapsedSec}s pct={progress:F2} (vanilla clients bail at ~20s, official server kicks host at ~51s)", "StartGameHost");
                    HealthLog.NoteAnom($"ANOM live kind=shipload elapsedSec={elapsedSec} pct={progress:F2} t={Utils.TimeStamp}");
                    nextShipLoadWarnAt += 5f;
                }

                yield return null;
            }

#if !ANDROID
            Application.backgroundLoadingPriority = prevLoadingPriority;
#endif

            GameObject result = AUClient.ShipLoadingAsyncHandle.Result;
            ShipStatus.Instance = result.GetComponent<ShipStatus>();
            AUClient.Spawn(ShipStatus.Instance);
            Logger.Info($"Successfully spawned ShipStatus for map {GameOptionsManager.Instance.CurrentGameOptions.MapId} ({Constants.MapNames[GameOptionsManager.Instance.CurrentGameOptions.MapId]})", "StartGameHost");
        }

        try
        {
            loadingBarManager.SetLoadingPercent(10f, StringNames.LoadingBarGameStart);
            loadingBarManager.loadingBar.loadingText.text = loadingTextText1;
        }
        catch (Exception e) { Utils.ThrowException(e); }

        DateTime start = DateTime.Now;
        DateTime firstReadyAt = DateTime.Now;
        bool anyReady = false;
        bool loggedCutoff = false;
        bool firstStep = true; // 待ちの前 (船の読み込み中) に Ready 済みの客は、いつ送ったか分からないので開始の時刻とみなす

        while (true)
        {
            var flag = true;
            // 本編の 10 秒 (Airship/Fungle 15 秒) では、マップの読み込みが遅い端末が読み込み中に切られる
            // (Android 系で開始受信から読み込み完了まで 12 秒超を実測)。全員揃えば即座に抜けるので長めに待つ
            bool largeMap = GameOptionsManager.Instance.CurrentGameOptions.MapId is 4 or 5;
            var num = largeMap ? 30 : 25;
            var totalSeconds = (float)(DateTime.Now - start).TotalSeconds;

            // ただし延ばせる長さには、ホストの外に 2 つの期限がある (本編 2026.12.1 の機械語と公式鯖の実測で確認):
            // - 読み込みの済んだ本編の客は、自分が Ready を送ってから 15 秒 (Airship/Fungle は 20 秒) のうちに全員の Ready と
            //   自分の配役が揃わないと自分から抜ける (CoStartGameClient の timeOut → CoWaitForDisconnect)。
            // - 公式鯖は StartGame から約 28 秒を過ぎて届いた開始のデータでホストを Hacking で切る。
            // どちらかに 3〜4 秒まで近づいたら延長をやめる。本編の上限より短くはしない。
            if (!anyReady)
            {
                for (var index = 0; index < AUClient.allClients.Count; ++index)
                {
                    ClientData c = AUClient.allClients[index];
                    if (c != null && c.Id != AUClient.ClientId && c.IsReady) { firstReadyAt = firstStep ? gameStartAt : DateTime.Now; anyReady = true; break; }
                }
            }

            firstStep = false;

            string cutoffReason = null;
            if ((DateTime.Now - gameStartAt).TotalSeconds >= 24)
                cutoffReason = "24s since StartGame";
            else if (anyReady && (DateTime.Now - firstReadyAt).TotalSeconds >= (largeMap ? 20 : 15) - 3)
                cutoffReason = "ready clients are about to leave";

            if (cutoffReason != null)
            {
                num = Math.Max(largeMap ? 15 : 10, Math.Min(num, (int)totalSeconds));
                if (!loggedCutoff)
                {
                    loggedCutoff = true;
                    Logger.Info($"Stop extending the load wait ({cutoffReason}, {totalSeconds:F1}s)", "StartGameHost");
                }
            }

            var clientsReady = 0;
            int allClientsCount = AUClient.allClients.Count;

            lock (AUClient.allClients)
            {
                // ReSharper disable once ForCanBeConvertedToForeach    <- foreach would throw an exception in case of a disconnect
                for (var index = 0; index < AUClient.allClients.Count; ++index)
                {
                    ClientData allClient = AUClient.allClients[index];

                    if (allClient.Id != AUClient.ClientId && !allClient.IsReady)
                    {
                        if (totalSeconds < (double)num)
                            flag = false;
                        else
                        {
                            AUClient.SendLateRejection(allClient.Id, DisconnectReasons.ClientTimeout);
                            allClient.IsReady = true;
                            AUClient.OnPlayerLeft(allClient, DisconnectReasons.ClientTimeout);
                        }
                    }
                    else
                        ++clientsReady;
                }
            }

            try
            {
                if (totalSeconds < (double)num)
                {
                    loadingBarManager.SetLoadingPercent(10 + (float)(totalSeconds / (double)num * 80.0), StringNames.LoadingBarGameStartWaitingPlayers);

                    int timeoutIn = num - (int)totalSeconds;
                    loadingBarManager.loadingBar.loadingText.text = string.Format(GetString("LoadingBarText.2"), clientsReady, allClientsCount, timeoutIn);
                }
            }
            catch (Exception e) { Utils.ThrowException(e); }

            if (!flag)
                yield return new WaitForEndOfFrame();
            else
                break;
        }

        AUClient.SendClientReady();
        yield return AssignRoles();
    }

    private static System.Collections.IEnumerator AssignRoles()
    {
        if (AmongUsClient.Instance.IsGameOver || GameStates.IsLobby || GameEndChecker.Ended) yield break;
        
        Options.AutoSetFactionMinMaxSettings();

        RpcSetRoleReplacer.Initialize();

        SelectCustomRoles();
        SelectAddonRoles();
        CalculateVanillaRoleCount();

        UpdateRoleTypeNums();

        foreach ((RoleTypes roleTypes, int roleNum) in RoleTypeNums)
            RoleOpt.SetRoleRate(roleTypes, roleNum, roleNum > 0 ? 100 : RoleOpt.GetChancePerGame(roleTypes));

        Statistics.OnRoleSelectionComplete();

        #region BasisChangingAddonsSetup

        try
        {
            BasisChangingAddons.Clear();

            var random = IRandom.Instance;

            if (Options.CurrentGameMode == CustomGameMode.Standard)
            {
                bool bloodlustSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Bloodlust, out IntegerOptionItem option0) ? option0.GetFloat() : 0) && CustomRoles.Bloodlust.IsEnable() && Options.GetNeutralKillingMaxLimit() > 0;
                bool physicistSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Physicist, out IntegerOptionItem option1) ? option1.GetFloat() : 0) && CustomRoles.Physicist.IsEnable();
                bool nimbleSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Nimble, out IntegerOptionItem option2) ? option2.GetFloat() : 0) && CustomRoles.Nimble.IsEnable();
                bool finderSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Finder, out IntegerOptionItem option3) ? option3.GetFloat() : 0) && CustomRoles.Finder.IsEnable();
                bool noisySpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Noisy, out IntegerOptionItem option4) ? option4.GetFloat() : 0) && CustomRoles.Noisy.IsEnable();
                bool examinerSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Examiner, out IntegerOptionItem option5) ? option5.GetFloat() : 0) && CustomRoles.Examiner.IsEnable();
                bool venomSpawn = random.Next(100) < (Options.CustomAdtRoleSpawnRate.TryGetValue(CustomRoles.Venom, out IntegerOptionItem option6) ? option6.GetFloat() : 0) && CustomRoles.Venom.IsEnable();

                if (Options.EveryoneCanVent.GetBool())
                {
                    nimbleSpawn = false;
                    physicistSpawn = false;
                    finderSpawn = false;
                    noisySpawn = false;
                    examinerSpawn = false;
                }

                HashSet<byte> bloodlustList = [], nimbleList = [], physicistList = [], finderList = [], noisyList = [], examinerList = [], venomList = [];
                bool hasBanned = Main.NeverSpawnTogetherCombos.TryGetValue(OptionItem.CurrentPreset, out Dictionary<CustomRoles, List<CustomRoles>> banned);

                if (nimbleSpawn || physicistSpawn || finderSpawn || noisySpawn || bloodlustSpawn || examinerSpawn || venomSpawn)
                {
                    foreach (PlayerControl player in Main.EnumeratePlayerControls())
                    {
                        if (IsBasisChangingPlayer(player.PlayerId, CustomRoles.Bloodlust)) continue;

                        KeyValuePair<byte, CustomRoles> kp = RoleResult.FirstOrDefault(x => x.Key == player.PlayerId);

                        // 役職メーカーの「だれかを えらぶ」「きえるボタンをおす」はシェイプシフト/ファントムの
                        // ボタンを能力に使うので、基底を変えるアドオンとは同居できない (能力の土台ごと奪われる)。
                        // CheckAddonConflict の arm はこの 7 種を通らない — ここが唯一の付与口なので、
                        // 除外はこの位置に置くこと。
                        if (EndKnot.Modules.Ekm.EkrManager.IsEkrShapeshiftBasis(kp.Value) || EndKnot.Modules.Ekm.EkrManager.GetEffectiveBasis(kp.Value) == EndKnot.Modules.Ekm.EkrBasis.Phantom) continue;

                        bool bloodlustBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Bloodlust));
                        bool nimbleBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Nimble));
                        bool physicistBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Physicist));
                        bool finderBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Finder));
                        bool noisyBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Noisy));
                        bool examinerBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Examiner));
                        bool venomBanned = hasBanned && banned.Any(x => x.Key == kp.Value && x.Value.Contains(CustomRoles.Venom));

                        if (kp.Value.IsCrewmate())
                        {
                            if (!bloodlustBanned && !kp.Value.IsTaskBasedCrewmate()) bloodlustList.Add(player.PlayerId);
                            if (!nimbleBanned) nimbleList.Add(player.PlayerId);

                            if (kp.Value.GetRoleTypes() == RoleTypes.Crewmate)
                            {
                                if (!physicistBanned) physicistList.Add(player.PlayerId);
                                if (!finderBanned) finderList.Add(player.PlayerId);
                                if (!noisyBanned) noisyList.Add(player.PlayerId);
                                
                                if (!examinerBanned && !kp.Value.UsesMeetingShapeshift())
                                    examinerList.Add(player.PlayerId);
                            }
                        }

                        if (kp.Value.IsImpostor() && kp.Value.GetRoleTypes() == RoleTypes.Impostor && !kp.Value.IncompatibleWithVenom() && !venomBanned)
                            venomList.Add(player.PlayerId);
                    }
                }

                Dictionary<CustomRoles, (bool SpawnFlag, HashSet<byte> RoleList)> roleSpawnMapping = new()
                {
                    { CustomRoles.Bloodlust, (bloodlustSpawn, bloodlustList) },
                    { CustomRoles.Nimble, (nimbleSpawn, nimbleList) },
                    { CustomRoles.Examiner, (examinerSpawn, examinerList) },
                    { CustomRoles.Finder, (finderSpawn, finderList) },
                    { CustomRoles.Physicist, (physicistSpawn, physicistList) },
                    { CustomRoles.Noisy, (noisySpawn, noisyList) },
                    { CustomRoles.Venom, (venomSpawn, venomList) }
                };

                for (var i = 0; i < roleSpawnMapping.Count; i++)
                {
                    (CustomRoles addon, (bool SpawnFlag, HashSet<byte> RoleList) value) = roleSpawnMapping.ElementAt(i);
                    if (value.RoleList.Count == 0) value.SpawnFlag = false;
                    if (!value.SpawnFlag) value.RoleList.Clear();

                    if (Main.GM.Value) value.RoleList.Remove(0);
                    value.RoleList.ExceptWith(ChatCommands.Spectators);

                    if (Main.AlwaysSpawnTogetherCombos.TryGetValue(OptionItem.CurrentPreset, out Dictionary<CustomRoles, List<CustomRoles>> combos) && combos.Values.Any(l => l.Contains(addon)))
                    {
                        HashSet<CustomRoles> roles = combos.Where(x => x.Value.Contains(addon)).Select(x => x.Key).ToHashSet();
                        HashSet<byte> players = RoleResult.Where(x => roles.Contains(x.Value) && x.Value.IsCrewmate() && (addon != CustomRoles.Bloodlust || x.Value.IsTasklessCrewmate()) && (addon == CustomRoles.Nimble || x.Value.GetRoleTypes() == RoleTypes.Crewmate) && !IsBasisChangingPlayer(x.Key, CustomRoles.Bloodlust)).Select(x => x.Key).ToHashSet();

                        if (players.Count > 0)
                        {
                            value.RoleList = players;
                            value.SpawnFlag = true;
                            roleSpawnMapping[addon] = value;
                        }
                    }

                    if (Main.SetAddOns.Values.Any(x => x.Contains(addon)))
                    {
                        value.SpawnFlag = true;
                        HashSet<byte> newRoleList = Main.SetAddOns.Where(x => x.Value.Contains(addon)).Select(x => x.Key).ToHashSet();
                        if (value.RoleList.Count != 1 || value.RoleList.First() != newRoleList.First()) value.RoleList = newRoleList;

                        roleSpawnMapping[addon] = value;
                    }
                }

                foreach ((CustomRoles addon, (bool spawnFlag, HashSet<byte> roleList)) in roleSpawnMapping)
                {
                    if (spawnFlag)
                    {
                        foreach ((CustomRoles otherAddon, (bool otherSpawnFlag, _)) in roleSpawnMapping)
                        {
                            if (otherAddon != addon && otherSpawnFlag && BasisChangingAddons.TryGetValue(otherAddon, out List<byte> otherList))
                                roleList.ExceptWith(otherList);
                        }

                        BasisChangingAddons[addon] = roleList.Shuffle().Take(addon.GetCount()).ToList();
                    }
                }
            }
        }
        catch (Exception e) { Utils.ThrowException(e); }

        #endregion

        // Start CustomRpcSender
        RpcSetRoleReplacer.StartReplace();

        // Assign roles and create role maps for desync roles
        RpcSetRoleReplacer.AssignDesyncRoles();
        RpcSetRoleReplacer.SendRpcForDesync();

        // Assign roles and create role maps for normal roles
        RpcSetRoleReplacer.AssignNormalRoles();
        RpcSetRoleReplacer.SendRpcForNormal();

        // Send all RPCs
        RpcSetRoleReplacer.Release();

        try
        {
            if (RoleResult.ContainsValue(CustomRoles.DoubleAgent))
            {
                foreach ((byte targetId, CustomRoles targetRole) in RoleResult)
                {
                    if (targetRole != CustomRoles.DoubleAgent) continue;

                    PlayerControl target = Utils.GetPlayerById(targetId);
                    if (target == null) continue;

                    foreach ((byte seerId, CustomRoles seerRole) in RoleResult)
                    {
                        if (seerId == targetId || !seerRole.IsImpostor()) continue;

                        PlayerControl seer = Utils.GetPlayerById(seerId);
                        if (seer == null) continue;

                        target.RpcSetRoleDesync(RoleTypes.Impostor, seer.OwnerId, setRoleMap: true);
                    }
                }
            }
        }
        catch (Exception e) { Utils.ThrowException(e); }

        try
        {
            foreach (PlayerControl pc in Main.EnumeratePlayerControls())
            {
                if (!Main.PlayerStates.ContainsKey(pc.PlayerId)) Main.PlayerStates[pc.PlayerId] = new PlayerState(pc.PlayerId);
                
                if (Main.PlayerStates[pc.PlayerId].MainRole != CustomRoles.NotAssigned) continue;

                CustomRoles role = Enum.TryParse($"{pc.Data.Role.Role}EndKnot", out CustomRoles parsedRole) ? parsedRole : CustomRoles.NotAssigned;
                if (role == CustomRoles.NotAssigned) Logger.SendInGame(string.Format(GetString("Error.InvalidRoleAssignment"), pc?.Data?.PlayerName), Color.red);

                Main.PlayerStates[pc.PlayerId].SetMainRole(role);
            }

            foreach (KeyValuePair<byte, CustomRoles> kv in RoleResult)
            {
                if (kv.Value.IsDesyncRole() || IsBasisChangingPlayer(kv.Key, CustomRoles.Bloodlust)) continue;

                if (!Main.PlayerStates.ContainsKey(kv.Key)) Main.PlayerStates[kv.Key] = new PlayerState(kv.Key);

                Main.PlayerStates[kv.Key].SetMainRole(kv.Value);
            }

            if (Options.CurrentGameMode != CustomGameMode.Standard)
            {
                foreach (KeyValuePair<byte, PlayerState> pair in Main.PlayerStates)
                    ExtendedPlayerControl.RpcSetCustomRole(pair.Key, pair.Value.MainRole);

                goto EndOfSelectRolePatch;
            }

            BasisChangingAddons.Do(x => x.Value.Do(y => Main.PlayerStates[y].SetSubRole(x.Key)));

            var overrideLovers = false;

            int presetLovers = Main.SetAddOns.Count(x => x.Value.Contains(CustomRoles.Lovers));

            if (presetLovers >= 2 && presetLovers % 2 == 0)
            {
                Main.LoversPlayers.Clear();
                Lovers.ResetPairs();
                overrideLovers = true;
                Logger.Warn("Lovers overridden by host's pre-set add-ons", "CustomRoleSelector");
            }

            foreach (KeyValuePair<byte, List<CustomRoles>> item in Main.SetAddOns)
            {
                if (Main.PlayerStates.TryGetValue(item.Key, out PlayerState state))
                {
                    foreach (CustomRoles role in item.Value)
                    {
                        if (role is CustomRoles.Nimble or CustomRoles.Physicist or CustomRoles.Bloodlust or CustomRoles.Finder or CustomRoles.Noisy or CustomRoles.Examiner or CustomRoles.Venom) continue;

                        state.SetSubRole(role);
                        if (overrideLovers && role == CustomRoles.Lovers) Main.LoversPlayers.Add(Utils.GetPlayerById(item.Key));

                        if (role.IsGhostRole()) GhostRolesManager.SpecificAssignGhostRole(item.Key, role, true);
                    }
                }
            }

            if (!overrideLovers && CustomRoles.Lovers.IsEnable() && (RoleResult.ContainsValue(CustomRoles.Hater) ? -1 : IRandom.Instance.Next(1, 100)) <= Lovers.LoverSpawnChances.GetInt()) AssignLoversRolesFromList();

            // Add-on assignment
            var aapc = Main.EnumerateAlivePlayerControls().Shuffle();
            if (Main.GM.Value) aapc.Remove(PlayerControl.LocalPlayer);
            aapc.RemoveAll(x => ChatCommands.Spectators.Contains(x.PlayerId));

            Dictionary<PlayerControl, int> addonNum = aapc.ToDictionary(x => x, _ => 0);

            AddonRolesList
                .Except(BasisChangingAddons.Keys)
                .Where(x => x.IsEnable() && aapc.Any(p => CustomRolesHelper.CheckAddonConflict(x, p)))
                .SelectMany(x => Enumerable.Repeat(x, Math.Clamp(x.GetCount(), 0, aapc.Count)))
                .Where(x => IRandom.Instance.Next(1, 100) <= (Options.CustomAdtRoleSpawnRate.TryGetValue(x, out IntegerOptionItem sc) ? sc.GetFloat() : 0))
                .OrderBy(x => Options.CustomAdtRoleSpawnRate.TryGetValue(x, out IntegerOptionItem sc) && sc.GetInt() == 100 ? IRandom.Instance.Next(100) : IRandom.Instance.Next(100, 1000))
                .Select(x =>
                {
                    PlayerControl suitablePlayer = aapc.OrderBy(p => addonNum[p]).FirstOrDefault(p => CustomRolesHelper.CheckAddonConflict(x, p));
                    if (suitablePlayer != null) addonNum[suitablePlayer]++;
                    return (Role: x, SuitablePlayer: suitablePlayer);
                })
                .DoIf(x => x.SuitablePlayer != null, x => Main.PlayerStates[x.SuitablePlayer.PlayerId].SetSubRole(x.Role));


            foreach (PlayerState state in Main.PlayerStates.Values)
            {
                if (Main.NeverSpawnTogetherCombos.TryGetValue(OptionItem.CurrentPreset, out Dictionary<CustomRoles, List<CustomRoles>> neverList) && neverList.TryGetValue(state.MainRole, out List<CustomRoles> bannedAddonList))
                    bannedAddonList.ForEach(state.RemoveSubRole);

                if (Main.AlwaysSpawnTogetherCombos.TryGetValue(OptionItem.CurrentPreset, out Dictionary<CustomRoles, List<CustomRoles>> alwaysList) && alwaysList.TryGetValue(state.MainRole, out List<CustomRoles> addonList))
                    addonList.ForEach(x => state.SetSubRole(x));

                if (!state.MainRole.IsImpostor() && !(state.MainRole == CustomRoles.Traitor && Traitor.CanGetImpostorOnlyAddons.GetBool()))
                    state.SubRoles.RemoveAll(x => x.IsImpOnlyAddon());

                if (state.SubRoles.Contains(CustomRoles.BananaMan))
                    Utils.RpcChangeSkin(state.Player, new());
                
                if (state.SubRoles.Contains(CustomRoles.Venom))
                    state.SubRoles.FindAll(x => x.IncompatibleWithVenom()).ForEach(state.RemoveSubRole);
            }

            // Must run before the sync loop below: sub-roles it adds are only broadcast to clients there
            try { EndKnot.Roles.Stack.Apply(); }
            catch (Exception e) { Utils.ThrowException(e); }

            foreach (KeyValuePair<byte, PlayerState> pair in Main.PlayerStates)
            {
                ExtendedPlayerControl.RpcSetCustomRole(pair.Key, pair.Value.MainRole);

                StringBuilder sb = new();

                foreach (CustomRoles subRole in pair.Value.SubRoles)
                {
                    ExtendedPlayerControl.RpcSetCustomRole(pair.Key, subRole);
                    sb.Append(subRole).Append(", ");
                }

                if (sb.Length > 0)
                {
                    sb.Remove(sb.Length - 2, 2);
                    Logger.Info($"{Main.AllPlayerNames.GetValueOrDefault(pair.Key, "Someone")} has sub roles: {sb}", "SelectRolesPatch");
                }
            }

            foreach (PlayerControl pc in Main.EnumeratePlayerControls())
            {
                try
                {
                    if (pc.Data.Role.Role == RoleTypes.Shapeshifter)
                        Main.CheckShapeshift[pc.PlayerId] = false;

                    if (pc.AmOwner && pc.GetCustomRole().GetDYRole() is RoleTypes.Shapeshifter or RoleTypes.Phantom)
                    {
                        foreach (PlayerControl target in Main.EnumeratePlayerControls())
                        {
                            target.Data.Role.CanBeKilled = true;

                            target.cosmetics.SetNameColor(Color.white);
                            target.Data.Role.NameColor = Color.white;
                        }
                    }
                }
                catch (Exception ex) { Logger.Error(ex.ToString(), "OnGameStartedPatch Add methods"); }
            }

            try
            {
                Stressed.Add();
                Asthmatic.Add();
                Circumvent.Add();
                Dynamo.Add();
                Spurt.Add();
                Allergic.Init();
                Amnesia.Init();
                Reroll.Init();
                Lovers.Init();
                Twins.Init();
                Eclipsed.Init();
                Faction.Init();
                LastNeutral.Init();
                LateTask.New(Tired.Reset, 7f, log: false);
                LateTask.New(OneWolf.ApplyDesync, 1.5f, log: false);
            }
            catch (Exception e) { Utils.ThrowException(e); }

            LateTask.New(CustomTeamManager.InitializeCustomTeamPlayers, 4f, log: false);

            if (overrideLovers)
            {
                Logger.Msg(Main.LoversPlayers.Join(x => x?.GetRealName()), "Lovers");
                RPC.SyncLoversPlayers();
            }

            EndOfSelectRolePatch:

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.HideAndSeek:
                    CustomHnS.StartSeekerBlindTime();
                    goto default;
                case CustomGameMode.CaptureTheFlag:
                    CaptureTheFlag.Init();
                    goto default;
                case CustomGameMode.NaturalDisasters:
                    NaturalDisasters.OnGameStart();
                    break;
                case CustomGameMode.KingOfTheZones:
                    KingOfTheZones.Init();
                    goto default;
                case CustomGameMode.Quiz:
                    Quiz.Init();
                    goto default;
                case CustomGameMode.BedWars:
                    BedWars.Initialize();
                    goto default;
                case CustomGameMode.Deathrace:
                    Deathrace.Init();
                    goto default;
                case CustomGameMode.Snowdown:
                    Snowdown.Init();
                    goto default;
                default:
                    if (Options.IntegrateNaturalDisasters.GetBool()) goto case CustomGameMode.NaturalDisasters;
                    break;
            }

            HudManager.Instance.SetHudActive(true);

            foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                pc.ResetKillCooldown(false);


            foreach (KeyValuePair<RoleTypes, int> roleType in RoleTypeNums)
            {
                var roleNum = 0;
                roleNum -= roleType.Value;
                RoleOpt.SetRoleRate(roleType.Key, roleNum, RoleOpt.GetChancePerGame(roleType.Key));
            }


            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.Standard:
                    GameEndChecker.SetPredicateToNormal();
                    break;
                case CustomGameMode.SoloPVP:
                    GameEndChecker.SetPredicateToSoloPVP();
                    break;
                case CustomGameMode.FFA:
                    GameEndChecker.SetPredicateToFFA();
                    break;
                case CustomGameMode.StopAndGo:
                    GameEndChecker.SetPredicateToStopAndGo();
                    break;
                case CustomGameMode.HotPotato:
                    GameEndChecker.SetPredicateToHotPotato();
                    break;
                case CustomGameMode.Speedrun:
                    GameEndChecker.SetPredicateToSpeedrun();
                    break;
                case CustomGameMode.HideAndSeek:
                    GameEndChecker.SetPredicateToHideAndSeek();
                    break;
                case CustomGameMode.CaptureTheFlag:
                    GameEndChecker.SetPredicateToCaptureTheFlag();
                    break;
                case CustomGameMode.NaturalDisasters:
                    GameEndChecker.SetPredicateToNaturalDisasters();
                    break;
                case CustomGameMode.RoomRush:
                    GameEndChecker.SetPredicateToRoomRush();
                    break;
                case CustomGameMode.KingOfTheZones:
                    GameEndChecker.SetPredicateToKingOfTheZones();
                    break;
                case CustomGameMode.Quiz:
                    GameEndChecker.SetPredicateToQuiz();
                    break;
                case CustomGameMode.TheMindGame:
                    GameEndChecker.SetPredicateToTheMindGame();
                    break;
                case CustomGameMode.BedWars:
                    GameEndChecker.SetPredicateToBedWars();
                    break;
                case CustomGameMode.Deathrace:
                    GameEndChecker.SetPredicateToDeathrace();
                    break;
                case CustomGameMode.Mingle:
                    GameEndChecker.SetPredicateToMingle();
                    break;
                case CustomGameMode.Snowdown:
                    GameEndChecker.SetPredicateToSnowdown();
                    break;
            }

            // Add players with unclassified roles to the list of players who require ResetCam.
            Main.ResetCamPlayerList.UnionWith(Main.PlayerStates.Where(p => (p.Value.MainRole.IsDesyncRole() && !p.Key.GetPlayer().UsesPetInsteadOfKill()) || p.Value.SubRoles.Contains(CustomRoles.Bloodlust)).Select(p => p.Key));
            Utils.CountAlivePlayers(true);

            try
            {
                string rolesStr = string.Join(",", Main.PlayerStates.Select(kv =>
                    $"{Main.AllPlayerNames.GetValueOrDefault(kv.Key, kv.Key.ToString()).RemoveHtmlTags()}:{kv.Value.MainRole}"));
                HealthLog.RecordGameStart(Options.CurrentGameMode, Main.PlayerStates.Count, rolesStr);
            }
            catch (Exception ex) { Utils.ThrowException(ex); }

            LateTask.New(() =>
            {
                Main.SetRoles = [];
                Main.SetAddOns = [];
                ChatCommands.DraftResult = [];
                ChatCommands.DraftRoles = [];

                if (Main.LoversPlayers.Count == 0)
                {
                    Lovers.ResetPairs();
                    Main.LoversPlayers = Main.EnumeratePlayerControls().Where(x => x.Is(CustomRoles.Lovers) || x.GetCustomRole() is CustomRoles.LovingCrewmate or CustomRoles.LovingImpostor).ToList();
                    RPC.SyncLoversPlayers();
                }
            }, 7f, log: false);

            if (Main.CurrentMap == MapNames.Airship && AmongUsClient.Instance.AmHost && Main.GM.Value) LateTask.New(() => PlayerControl.LocalPlayer.NetTransform.SnapTo(new(15.5f, 0.0f), (ushort)(PlayerControl.LocalPlayer.NetTransform.lastSequenceId + 8)), 15f, "GM Auto-TP Failsafe"); // TP to Main Hall

            LateTask.New(() => Main.HasJustStarted = false, 12f, "HasJustStarted to false");
        }
        catch (Exception ex)
        {
            Utils.ErrorEnd("Select Role Postfix");
            Utils.ThrowException(ex);
            yield break;
        }
        
        
        LoadingBarManager loadingBarManager = LoadingBarManager.Instance;
        // マネージド IEnumerator を yield return で直接ネストしない (GameOptionsSender.ShouldYieldFrame のコメント参照)。
        // 手動ポンプなら子の yield 値がそのまま通り、Il2CppManagedEnumerator ラッパー (+strong GCHandle) が生成されない。
        System.Collections.IEnumerator loadingBarTo95 = loadingBarManager.WaitAndSmoothlyUpdate(90f, 95f, 1f, GetString("LoadingBarText.1"));
        while (loadingBarTo95.MoveNext()) yield return loadingBarTo95.Current;

        // v4 暗転根治 (2026-07-21): 1.2s 待ちの撤去だけでは大人数ゲームで暗転が再発した。真因は二層レートゲート。
        // qa.Wait() は DataFlagRateLimiter が SendOrDisconnect を呼ぶまでしか待たず、その先の PacketRateGate
        // (25/s FIFO) はキュー非空だと実送信せず自キューへ積み直す (TryGate) ため、開始バースト (∝N²) の後ろに
        // 並んだ復元 Data はワイヤ上で roles の 1.8s+ 後になり、クライアント intro が全員 Disconnected のまま
        // 構築されて死ぬ (BlackoutProbe 2026-07-21 15:09 暗転ゲームのみ gateQueue=44〜57・クリーンゲームは 0)。
        // 対策 = TOHK パリティ: 先に両層の実ドレイン完了を待ち、fake→roles→復元は直送窓でワイヤ直行させる
        // (復元が roles 直後に乗ることの構造保証)。ドレインがタイムアウトした場合は追い越し (順序逆転 =
        // 既知の暗転原因型) を作らないよう直送せず従来のゲート経由に fallback する。
        // Rollback bit: create EndKnot_DATA/disable_start_direct_window.txt to skip drain+direct window.
        bool directWindow = !DisableStartDirectWindow();

        // 緩和: キック実測の連言は「劣化しきったリンク × 開始バースト」(送信量単独でも
        // 劣化単独でも蹴られていない)。開始バーストを流す前に
        // リンク回復を最大 4 秒待つことで連言の成立自体を避ける。回復しなければ従来通り開始する
        // (開始を無期限に人質へ取らない) が、その事実を恒久チャネルへ残す = 連言仮説の 1-bit 計器を兼ねる。
        // ⚠️ 順序契約: この待ちは必ず drain 待ちより【前】に置く — 後に置くと、劣化スロットル (12/s) の
        // まま drain がタイムアウト → 直送窓が落ちて v4 暗転根治が壊れる。
        // ⚠️ 待ち上限 4s + 劣化時 drain 上限 10s + SetToRolesGap 既定 1.5s = 最悪 15.5s (復元の既定 0.5s 待ちは
        // roles dispatch の後なので客の自主退出には効かない)。バニラ客は roles dispatch まで ~20s で自主退出するため、
        // 合計をこの予算内に必ず収めること。
        // ⚠️ delay_set_to_roles.txt と delay_disconnected_restore.txt に大きな値を入れると理論上 34s まで伸びて
        // この予算を壊す (通常運用ではどちらのファイルも不在 = 既定値)。デバッグ用途でのみ使うこと。
        // Rollback bit: EndKnot_DATA/disable_start_link_wait.txt で待ち自体をスキップ (再ビルド不要)。
        if (!DisableStartLinkWait() && HealthLog.IsLinkDegradedNow(out string linkDetail0))
        {
            float linkWaitStart = Time.realtimeSinceStartup;
            float nextLinkProbe = 0f;
            bool linkStillDegraded = true;
            string linkDetail = linkDetail0;

            while (Time.realtimeSinceStartup - linkWaitStart < 4f)
            {
                if (Time.realtimeSinceStartup >= nextLinkProbe)
                {
                    nextLinkProbe = Time.realtimeSinceStartup + 0.5f;
                    linkStillDegraded = HealthLog.IsLinkDegradedNow(out linkDetail);
                    if (!linkStillDegraded) break;
                }

                yield return null;
            }

            if (linkStillDegraded)
                HealthLog.NoteAnom($"ANOM live kind=startdegraded waitedSec={Time.realtimeSinceStartup - linkWaitStart:F1} {linkDetail} t={Utils.TimeStamp}");
            else
                Logger.Info($"BlackoutProbe: link recovered in {Time.realtimeSinceStartup - linkWaitStart:F1}s before start burst (was: {linkDetail0})", "BlackoutProbe");
        }

        if (directWindow)
        {
            float drainStart = Time.realtimeSinceStartup;
            // 劣化スロットル中は 12/s しか吐けないので、25/s 前提の 6s 固定だと同じ backlog で
            // タイムアウト → 直送窓喪失 (暗転リスク) になる。予算に合わせて上限を延ばす。
            float drainTimeout = PacketRateGate.DegradedThrottleActive ? 10f : 6f;

            while ((PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0) && Time.realtimeSinceStartup - drainStart < drainTimeout)
                yield return null;

            if (PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0)
            {
                directWindow = false;
                Logger.Error($"BlackoutProbe: pre-start drain timed out after {drainTimeout:F0}s (gateQueue={PacketRateGate.PendingCount}, dataQueue={DataFlagRateLimiter.PendingCount}) — falling back to gated sends for this game", "BlackoutProbe");
            }
            else
                Logger.Info($"BlackoutProbe: rate-gate queues drained in {Time.realtimeSinceStartup - drainStart:F2}s — opening direct-send window for fake/roles/restore", "BlackoutProbe");
        }
        else
            Logger.Warn("disable_start_direct_window.txt present: keeping gated sends (known to delay the Disconnected restore behind big-game bursts)", "BlackoutProbe");

        PacketRateGate.StartWindowBypass = directWindow;
        DataFlagRateLimiter.StartWindowBypass = directWindow;

        try
        {

        // BlackoutProbe: v3 機序 (Disconnected 復元がクライアント intro に間に合わない疑い) の
        // wire 時刻計器。ホストローカルログのみ・送信への影響ゼロ。
        float probeSetStart = Time.realtimeSinceStartup;

        // 開始送信窓のリンク統計を段ごとに残す計器 (Modules/StartWindowProbe.cs)。同じく送信ゼロ。
        StartWindowProbe.BeginGame();

        foreach (PlayerControl pc in PlayerControl.AllPlayerControls)
        {
            if (!pc.Data)
                while (!pc.Data)
                    yield return null;

            pc.Data.Disconnected = true;
        }

        // Upstream yields on qa.Wait() here to get the Disconnected=true data on the wire before
        // SetRoleSelf below. ⚠ 2026-09-08 実測: レート制限待ちが無ければこれは常に 0.00s で返り、
        // 実質の間隔を作らない (追い越しを止めているのは下の SetToRolesGap の実時間待ちの方)。
        // ここは「キューに積んだまま先へ進まない」ことだけを保証する。
        {
            var qa = Utils.SendGameData();
            if (qa != null)
            {
                while (!qa.Done) yield return null;
                if (qa.Dropped) yield break;
            }
        }

        StartWindowProbe.MarkPhase("set");

        Logger.Info("Successfully set everyone's data as Disconnected", "StartGameHost");
        Logger.Info($"BlackoutProbe: Disconnected=true wired {Time.realtimeSinceStartup - probeSetStart:F2}s after set start (chunks={Utils.LastSendGameDataChunks}, gateQueue={PacketRateGate.PendingCount}, video={Modules.Media.LoadingScreenVideo.IsShowing})", "BlackoutProbe");

        // 客側のイントロ起動条件は「本人役職の SetRole を受けた瞬間に全員 Disconnected=true」で、外れると
        // 客は二度と再評価しないためその客は一生イントロが始まらない (= 暗転)。上の qa 待ちは 0.00s で返るので
        // 間隔を作れず、単一パケットの set でも後発の本人役職 RPC に追い越される (2026-09-08 実測)。
        // ここで実時間の間隔を空けて set の先着を担保する。秒数は SetToRolesGap() 参照。
        // ⚠️ この待ちの間だけ直送窓 (StartWindowBypass) は必ず閉じる。開けたまま実時間 yield すると、
        // 窓中に走る無関係な送信が予算免除のまま流れる露出を作り直してしまう (v4 が意図的に潰した面)。
        // 兄弟 MeetingStartWire と同じ「drain → 開ける → 送る → 閉じる」の形を保つため、待ちの後に
        // 同じドレインを掛け直してから開け直す。ゲートは FIFO なので roles/restore の順序は入れ替わらない。
        float setToRolesGap = SetToRolesGap();

        if (setToRolesGap > 0f)
        {
            // A/B 用の切り戻し: EndKnot_DATA/keep_bypass_during_gap.txt を置くと待ちの間も直送窓を開けたままにする
            // (= bypass 修正前の挙動)。既定は閉じる。
            bool closeBypass = !KeepBypassDuringGap();

            if (closeBypass)
            {
                PacketRateGate.StartWindowBypass = false;
                DataFlagRateLimiter.StartWindowBypass = false;
            }

            yield return new WaitForSecondsRealtime(setToRolesGap);

            if (directWindow && closeBypass)
            {
                float regainStart = Time.realtimeSinceStartup;
                float regainTimeout = PacketRateGate.DegradedThrottleActive ? 10f : 6f;

                while ((PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0) && Time.realtimeSinceStartup - regainStart < regainTimeout)
                    yield return null;

                if (PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0)
                {
                    directWindow = false;
                    Logger.Error($"BlackoutProbe: post-gap drain timed out after {regainTimeout:F0}s (gateQueue={PacketRateGate.PendingCount}, dataQueue={DataFlagRateLimiter.PendingCount}) — falling back to gated sends for this game", "BlackoutProbe");
                }
            }

            if (closeBypass)
            {
                PacketRateGate.StartWindowBypass = directWindow;
                DataFlagRateLimiter.StartWindowBypass = directWindow;
            }

            Logger.Info($"BlackoutProbe: waited {setToRolesGap:F2}s between the Disconnected set and the self-role dispatch (directWindow={directWindow}, closeBypass={closeBypass})", "BlackoutProbe");
            StartWindowProbe.MarkPhase("gap");
        }
        else
            Logger.Warn("delay_set_to_roles.txt requests no gap: the self-role RPCs can overtake the Disconnected set (known to stall the client intro)", "BlackoutProbe");

        // v4: ローディングバー演出 (旧: ここで 95→100 の1秒) は直送窓の外 (restore 完了後) へ移動。
        // 窓中の実時間 yield を無くし、無関係な送信が予算免除を受ける露出を数フレームに縮める。
        float probeRolesStart = Time.realtimeSinceStartup;
        Main.EnumeratePlayerControls().Do(SetRoleSelf);

        RpcSetRoleReplacer.EndReplace();

        // ここが v3 の急所: この時点で SetRole 系はクライアントへ発ち、クライアントは intro 構築を
        // 始められる。復元 (下の Disconnected=false) がこれよりどれだけ遅れて wire に乗るかを測る。
        Logger.Info($"BlackoutProbe: roles dispatched {Time.realtimeSinceStartup - probeRolesStart:F2}s after roles start (gateQueue={PacketRateGate.PendingCount})", "BlackoutProbe");

        StartWindowProbe.MarkPhase("roles");

        // 2026-07-20: 旧来の 1.2s 固定待ちは「復元がクライアントの intro 構築に間に合わない」側の危険窓だったので
        // 一度は即復元にした (TOHK の契約「イントロが始まるまでに戻す」StandardIntro.cs:140)。
        // 2026-09-13 実機 (客 4 台・20 ゲーム): 本人役職 (targeted) と復元 (broadcast) を同じ瞬間に出すと
        // 中継で復元が先着する客が出て、イントロ起動条件 (全員 Disconnected) が落ちる (即時 5/40 客ゲーム vs
        // 0.5s 後 0/40)。復元は本人役職の 0.5s 後に送る。クライアントの陣営表示は最初の判定から 1.9s 以内に
        // 復元が着けば壊れないので、0.5s は窓の内側。EndKnot_DATA/delay_disconnected_restore.txt の本文
        // (0〜10 秒・0 = 即時) で上書きできる。
        float restoreDelay = DisconnectedRestoreDelay();

        if (restoreDelay > 0f)
        {
            // 上の gap 待ちと同じ型: 実時間 yield の間は直送窓を閉じ (無関係な送信を予算免除のまま流さない)、
            // 待ちの後にドレインを掛け直してから開け直す。ゲートは FIFO なので順序は入れ替わらない。
            PacketRateGate.StartWindowBypass = false;
            DataFlagRateLimiter.StartWindowBypass = false;

            yield return new WaitForSecondsRealtime(restoreDelay);

            if (directWindow)
            {
                float regainStart = Time.realtimeSinceStartup;
                float regainTimeout = PacketRateGate.DegradedThrottleActive ? 10f : 6f;

                while ((PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0) && Time.realtimeSinceStartup - regainStart < regainTimeout)
                    yield return null;

                if (PacketRateGate.PendingCount > 0 || DataFlagRateLimiter.PendingCount > 0)
                {
                    directWindow = false;
                    Logger.Error($"BlackoutProbe: pre-restore drain timed out after {regainTimeout:F0}s (gateQueue={PacketRateGate.PendingCount}, dataQueue={DataFlagRateLimiter.PendingCount}) — falling back to gated sends for the restore", "BlackoutProbe");
                }
            }

            PacketRateGate.StartWindowBypass = directWindow;
            DataFlagRateLimiter.StartWindowBypass = directWindow;

            Logger.Info($"BlackoutProbe: waited {restoreDelay:F2}s after the self-role dispatch before the Disconnected restore (directWindow={directWindow})", "BlackoutProbe");
        }

        foreach (PlayerControl pc in PlayerControl.AllPlayerControls)
        {
            if (!pc || !pc.Data) continue;

            bool disconnected = Main.PlayerStates.TryGetValue(pc.PlayerId, out var state) && state.IsDead && state.deathReason == PlayerState.DeathReason.Disconnected;
            pc.Data.Disconnected = disconnected;
        }

        float probeRestoreQueued = Time.realtimeSinceStartup;

        {
            var qa = Utils.SendGameData();
            if (qa != null)
                while (!qa.Done)
                    yield return null;
        }

        Logger.Info($"BlackoutProbe: restore wired +{Time.realtimeSinceStartup - probeRolesStart:F2}s after roles dispatch start (queue-drain {Time.realtimeSinceStartup - probeRestoreQueued:F2}s, gateQueue={PacketRateGate.PendingCount}, video={Modules.Media.LoadingScreenVideo.IsShowing})", "BlackoutProbe");

        StartWindowProbe.MarkPhase("restore");
        StartWindowProbe.Report();

        // restore がワイヤに乗ったら窓は即クローズ (finally は中断時の保険として残す)。
        PacketRateGate.StartWindowBypass = false;
        DataFlagRateLimiter.StartWindowBypass = false;

        }
        finally
        {
            PacketRateGate.StartWindowBypass = false;
            DataFlagRateLimiter.StartWindowBypass = false;

            // 窓が途中で終わった時 (qa.Dropped の yield break / 例外) も、揃っている段だけは残す。
            StartWindowProbe.Report();
        }

        // 窓の外へ移したローディングバー演出 (95→100)。送信には無関係な純演出。
        System.Collections.IEnumerator loadingBarTo100 = loadingBarManager.WaitAndSmoothlyUpdate(95f, 100f, 1f, GetString("LoadingBarText.1"));
        while (loadingBarTo100.MoveNext()) yield return loadingBarTo100.Current;
        loadingBarManager.ToggleLoadingBar(false);
    }

    // 0 = 遅延なし (既定)。ファイルが在れば 1.2 秒、本文に 0.1〜10 の数値が書いてあればその秒数まで待つ。
    // クライアントの開始コルーチンは「自役職の受信 → 約 1.9 秒の固定待ち → イントロ開始」と進み、この窓の中に
    // Disconnected 復元が着弾するとそのコルーチンが二度と進まなくなる (2026-09-08 実機実測: 窓の中で 8/20 が
    // 発症・3.5 秒まで遅らせると 0/10)。ただし遅らせると今度はイントロの陣営表示 (teamToShow) が窓の終端で
    // 組まれるときに全員切断のままになり、乗組員/仲間が 1 人も映らなくなる。両立しないので既定は遅延なしのまま、
    // 遅らせたいときだけこのファイルで切り替える。
    // 既定 1.5 秒。実測 (2026-09-08 ABAB・4 客 × 9 ゲーム) は 0 秒で 6/12 発症・0.5 秒で 1/12・1.0 秒で 0/12 で、
    // 1.5 秒はそこへ 0.5 秒の余裕を足した値。5 人構成は set が単一パケット (chunks=1) に収まる最も易しい条件で、
    // 人数が増えるほど set は複数チャンクに割れて着弾が遅れるため、実測値ちょうどでは足りない。
    // 調整/切り戻し: EndKnot_DATA/delay_set_to_roles.txt の本文に 0〜10 の秒数 (0 = 間隔なし = 旧挙動)。
    private const float DefaultSetToRolesGap = 1.5f;

    private static bool KeepBypassDuringGap()
    {
        try { return System.IO.File.Exists($"{Main.DataPath}/EndKnot_DATA/keep_bypass_during_gap.txt"); }
        catch { return false; }
    }

    private static float SetToRolesGap()
    {
        try
        {
            string path = $"{Main.DataPath}/EndKnot_DATA/delay_set_to_roles.txt";
            if (!System.IO.File.Exists(path)) return DefaultSetToRolesGap;

            string body = System.IO.File.ReadAllText(path).Trim();
            return float.TryParse(body, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v is >= 0f and <= 10f ? v : DefaultSetToRolesGap;
        }
        catch { return DefaultSetToRolesGap; }
    }

    // 復元の待ち (本人役職の送信からの秒数)。既定 0.5s。ファイルがあればその本文 (0〜10・0 = 即時) を採る。
    private const float DefaultDisconnectedRestoreDelay = 0.5f;

    private static float DisconnectedRestoreDelay()
    {
        try
        {
            string path = $"{Main.DataPath}/EndKnot_DATA/delay_disconnected_restore.txt";
            if (!System.IO.File.Exists(path)) return DefaultDisconnectedRestoreDelay;

            string body = System.IO.File.ReadAllText(path).Trim();
            return float.TryParse(body, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v is >= 0f and <= 10f ? v : DefaultDisconnectedRestoreDelay;
        }
        catch { return DefaultDisconnectedRestoreDelay; }
    }

    private static bool DisableStartDirectWindow()
    {
        try { return System.IO.File.Exists($"{Main.DataPath}/EndKnot_DATA/disable_start_direct_window.txt"); }
        catch { return false; }
    }

    private static bool DisableStartLinkWait()
    {
        try { return System.IO.File.Exists($"{Main.DataPath}/EndKnot_DATA/disable_start_link_wait.txt"); }
        catch { return false; }
    }

    private static bool IsBasisChangingPlayer(byte id, CustomRoles role)
    {
        return BasisChangingAddons.TryGetValue(role, out List<byte> list) && list.Contains(id);
    }

    private static void AssignDesyncRole(CustomRoles role, PlayerControl player, Dictionary<byte, CustomRpcSender> senders, Dictionary<(byte, byte), (RoleTypes, CustomRoles)> rolesMap, RoleTypes baseRole, RoleTypes hostBaseRole = RoleTypes.Crewmate)
    {
        try
        {
            if (player == null) return;

            byte hostId = PlayerControl.LocalPlayer.PlayerId;
            bool isHost = player.PlayerId == hostId;

            Main.PlayerStates[player.PlayerId].SetMainRole(role);

            // Shapeshifter/Phantom はホスト自身も実基底が必要 (変身/Vanish ボタンは vanilla の
            // RoleBehaviour からしか生えないため、Crewmate に落とすとホストだけ能力ボタンが消える —
            // WaveCannon 実機テスト 2026-07-05 で発覚。selfRole はローカル適用のみで他クライアントへの
            // RPC には乗らない (othersRole は不変) ので anticheat 面の変化はない)。
            RoleTypes selfRole = isHost ? baseRole is RoleTypes.Shapeshifter or RoleTypes.Phantom ? baseRole : hostBaseRole : baseRole;
            RoleTypes othersRole = isHost ? RoleTypes.Crewmate : RoleTypes.Scientist;

            // Set Desync role for self and for others
            foreach (PlayerControl target in Main.EnumeratePlayerControls())
            {
                try
                {
                    RoleTypes targetRoleType = othersRole;
                    CustomRoles targetCustomRole = RoleResult.GetValueOrDefault(target.PlayerId, CustomRoles.CrewmateEndKnot);

                    if (targetCustomRole.GetVNRole() is CustomRoles.Noisemaker) targetRoleType = RoleTypes.Noisemaker;

                    rolesMap[(player.PlayerId, target.PlayerId)] = player.PlayerId != target.PlayerId ? (targetRoleType, targetCustomRole) : (selfRole, role);
                }
                catch (Exception e) { Utils.ThrowException(e); }
            }

            // Set Desync role for others
            foreach (PlayerControl seer in Main.EnumeratePlayerControls())
            {
                try
                {
                    if (player.PlayerId != seer.PlayerId)
                        rolesMap[(seer.PlayerId, player.PlayerId)] = (othersRole, role);
                }
                catch (Exception e) { Utils.ThrowException(e); }
            }


            RpcSetRoleReplacer.OverriddenSenderList.Add(senders[player.PlayerId]);

            // Set role for host, but not self
            // canOverride should be false for the host during assign
            if (!isHost) player.SetRole(othersRole, false);

            Logger.Info($"Registered Role: {player.Data?.PlayerName} => {role} : RoleType for self => {selfRole}, for others => {othersRole}", "AssignDesyncRoles");
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    private static void MakeDesyncSender(Dictionary<byte, CustomRpcSender> senders, Dictionary<(byte, byte), (RoleTypes, CustomRoles)> rolesMap)
    {
        try
        {
            foreach (PlayerControl seer in Main.EnumeratePlayerControls())
            {
                foreach (PlayerControl target in Main.EnumeratePlayerControls())
                {
                    try
                    {
                        if (seer.PlayerId == target.PlayerId || target.AmOwner) continue;

                        if (rolesMap.TryGetValue((seer.PlayerId, target.PlayerId), out (RoleTypes, CustomRoles) roleMap))
                        {
                            int targetClientId = target.OwnerId;
                            if (targetClientId == -1) continue;

                            RoleTypes roleType = roleMap.Item1;
                            CustomRpcSender sender = senders[seer.PlayerId];
                            if (sender.RpcSetRole(seer, roleType, targetClientId))
                                RpcSetRoleReplacer.SenderRpcCount[sender] = RpcSetRoleReplacer.SenderRpcCount.GetValueOrDefault(sender) + 1;
                        }
                    }
                    catch (Exception e) { Utils.ThrowException(e); }
                }
            }
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    private static void SetRoleSelf(PlayerControl target)
    {
        try
        {
            if (!target) return;

            int targetClientId = target.OwnerId;
            if (targetClientId == -1) return;

            RoleTypes roleType = RpcSetRoleReplacer.RoleMap.TryGetValue((target.PlayerId, target.PlayerId), out (RoleTypes RoleType, CustomRoles CustomRole) roleMap)
                ? roleMap.RoleType
                : RpcSetRoleReplacer.StoragedData[target.PlayerId];

            RoleTypes displayRole = roleType;

            if (Options.CurrentGameMode == CustomGameMode.Standard)
            {
                if (target.Is(Team.Crewmate) && roleType is not (RoleTypes.Crewmate or RoleTypes.Scientist or RoleTypes.Engineer or RoleTypes.Noisemaker or RoleTypes.Tracker or RoleTypes.Detective or RoleTypes.CrewmateGhost or RoleTypes.GuardianAngel))
                    displayRole = RoleTypes.Crewmate;

                if (target.Is(Team.Impostor) && roleType is not (RoleTypes.Impostor or RoleTypes.Shapeshifter or RoleTypes.Phantom or RoleTypes.Viper or RoleTypes.ImpostorGhost))
                    displayRole = RoleTypes.Impostor;

                if (target.Is(CustomRoles.Bloodlust))
                {
                    roleType = RoleTypes.Impostor;
                    displayRole = RoleTypes.Impostor;
                }
                else if (target.Is(CustomRoles.DoubleAgent))
                    displayRole = RoleTypes.Crewmate;
            }

            if (displayRole != roleType) RpcSetRoleReplacer.OverriddenTeamRevealScreen[target.PlayerId] = roleType;
            target.RpcSetRoleDesync(displayRole, targetClientId);
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    private static void AssignLoversRolesFromList()
    {
        try
        {
            if (CustomRoles.Lovers.IsEnable() && !RoleResult.ContainsValue(CustomRoles.Romantic))
            {
                Main.LoversPlayers.Clear();
                Lovers.ResetPairs();
                AssignLoversRoles();
            }
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    private static void AssignLoversRoles(int rawCount = -1)
    {
        try
        {
            if (Lovers.LegacyLovers.GetBool())
            {
                Main.LoversPlayers = Main.EnumeratePlayerControls().Where(x => x.GetCustomRole() is CustomRoles.LovingCrewmate or CustomRoles.LovingImpostor).Take(2).ToList();
                RPC.SyncLoversPlayers();
                return;
            }

            List<PlayerControl> allPlayers = Main.EnumeratePlayerControls().Where(pc => (!Main.NeverSpawnTogetherCombos.TryGetValue(OptionItem.CurrentPreset, out Dictionary<CustomRoles, List<CustomRoles>> bannedCombos) || bannedCombos.All(x => !pc.Is(x.Key) || !x.Value.Contains(CustomRoles.Lovers))) && !pc.Is(CustomRoles.GM) && (!pc.HasSubRole() || pc.GetCustomSubRoles().Count < Options.NoLimitAddonsNumMax.GetInt()) && pc.GetCustomRole() is not (CustomRoles.Altruist or CustomRoles.Provocateur or CustomRoles.Dictator or CustomRoles.DoubleAgent or CustomRoles.Nuker or CustomRoles.Bomber or CustomRoles.Curser or CustomRoles.Hater or CustomRoles.God or CustomRoles.Revenant) && (!pc.IsCrewmate() || Lovers.CrewCanBeInLove.GetBool()) && (!pc.GetCustomRole().IsNeutral() || Lovers.NeutralCanBeInLove.GetBool()) && (!pc.Is(CustomRoleTypes.Coven) || Lovers.CovenCanBeInLove.GetBool()) && (!pc.IsImpostor() || Lovers.ImpCanBeInLove.GetBool())).ToList();
            const CustomRoles role = CustomRoles.Lovers;
            // 人数オプションは組の数 — 2人ずつ組にし、候補が奇数なら余りの1人は恋人にしない
            int count = Math.Clamp(rawCount, 0, allPlayers.Count);
            if (rawCount == -1) count = Math.Clamp(role.GetCount() * 2, 0, allPlayers.Count);
            count -= count % 2;

            if (count <= 0) return;

            for (var i = 0; i < count; i++)
            {
                PlayerControl player = allPlayers.RandomElement();
                Main.LoversPlayers.Add(player);
                Lovers.PairOf[player.PlayerId] = i / 2;
                allPlayers.Remove(player);
                Main.PlayerStates[player.PlayerId].SetSubRole(role);
                Logger.Info($"Add-on assigned: {player.Data?.PlayerName} = {player.GetCustomRole()} + {role}", "Assign Lovers");
            }

            RPC.SyncLoversPlayers();
        }
        catch (Exception e) { Utils.ThrowException(e); }
    }

    // https://github.com/0xDrMoe/TownofHost-Enhanced/blob/41566d58e4217c38542df5b91f507045a6394908/Patches/onGameStartedPatch.cs#L667
    [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcSetRole))]
    [HarmonyPriority(Priority.High)]
    public static class RpcSetRoleReplacer
    {
        public static bool BlockSetRole;
        private static Dictionary<byte, CustomRpcSender> Senders = [];
        public static Dictionary<byte, RoleTypes> StoragedData = [];
        public static Dictionary<(byte SeerID, byte TargetID), (RoleTypes RoleType, CustomRoles CustomRole)> RoleMap = [];
        public static List<CustomRpcSender> OverriddenSenderList = [];
        public static Dictionary<byte, RoleTypes> OverriddenTeamRevealScreen = [];

        // --- Assignment-burst instrumentation ---
        // When RecordSetRoles is on (only during role assignment), every CustomRpcSender.RpcSetRole
        // appends (player, role, targetClientId) here. Used to measure the assignment burst's RPC count
        // and reconstruct each client's effective view (last-write-wins) for behavior-diffing builds.
        // A passing 2-player local test is NOT evidence of a fix; this lets us read the actual count.
        public static bool RecordSetRoles;
        public static readonly List<(byte Player, ushort Role, int TargetClientId)> SetRoleLog = [];

        // Per-sender SetRole RPC count, so Release() can pace each sender through DataFlagRateLimiter with
        // the correct cost (calls). On the official server the assignment burst (hundreds of reliable
        // GameDataTo RPCs in one frame) exceeds the ~23 RPC/sec rate limit and self-kicks the host;
        // routing the flush through the limiter spreads it out. Identical RPCs/order = no behavior change.
        public static readonly Dictionary<CustomRpcSender, int> SenderRpcCount = [];

        public static void Initialize()
        {
            BlockSetRole = true;
            Senders = [];
            RoleMap = [];
            StoragedData = [];
            OverriddenSenderList = [];
            OverriddenTeamRevealScreen = [];
        }

        // ReSharper disable once MemberHidesStaticFromOuterClass
        // ReSharper disable once UnusedMember.Global
        public static bool Prefix()
        {
            return !BlockSetRole;
        }

        public static void StartReplace()
        {
            try
            {
                SetRoleLog.Clear();
                SenderRpcCount.Clear();
                RecordSetRoles = true;

                foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                {
                    try
                    {
                        Senders[pc.PlayerId] = CustomRpcSender.Create($"{pc.name}'s SetRole Sender", SendOption.Reliable)
                            .StartMessage(pc.OwnerId);
                    }
                    catch (Exception e) { Utils.ThrowException(e); }
                }
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        public static void AssignDesyncRoles()
        {
            // Assign desync roles
            try
            {
                foreach ((byte playerId, CustomRoles role) in RoleResult)
                {
                    try
                    {
                        if (role.IsDesyncRole() || IsBasisChangingPlayer(playerId, CustomRoles.Bloodlust))
                            AssignDesyncRole(role, Utils.GetPlayerById(playerId), Senders, RoleMap, ForceImp(playerId) ? RoleTypes.Impostor : role.GetDYRole());
                    }
                    catch (Exception e) { Utils.ThrowException(e); }
                }
            }
            catch (Exception e) { Utils.ThrowException(e); }

            return;

            bool ForceImp(byte id) => IsBasisChangingPlayer(id, CustomRoles.Bloodlust) || (Options.CurrentGameMode == CustomGameMode.Speedrun && Speedrun.CanKill.Contains(id));
        }

        public static void SendRpcForDesync()
        {
            try { MakeDesyncSender(Senders, RoleMap); }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        public static void AssignNormalRoles()
        {
            try
            {
                List<byte> doneIds = [];

                try
                {
                    foreach ((byte playerId, CustomRoles role) in RoleResult)
                    {
                        try
                        {
                            PlayerControl player = Utils.GetPlayerById(playerId);
                            if (player == null || role.IsDesyncRole()) continue;

                            if (Options.CurrentGameMode == CustomGameMode.Speedrun && Speedrun.CanKill.Contains(playerId)) continue;

                            RoleTypes roleType = role.GetRoleTypes();

                            if (BasisChangingAddons.FindFirst(x => x.Value.Contains(playerId), out KeyValuePair<CustomRoles, List<byte>> kvp))
                            {
                                if (kvp.Key == CustomRoles.Bloodlust) continue;

                                roleType = kvp.Key switch
                                {
                                    CustomRoles.Nimble => RoleTypes.Engineer,
                                    CustomRoles.Physicist => RoleTypes.Scientist,
                                    CustomRoles.Finder => RoleTypes.Tracker,
                                    CustomRoles.Noisy => RoleTypes.Noisemaker,
                                    CustomRoles.Examiner => RoleTypes.Detective,
                                    CustomRoles.Venom => RoleTypes.Viper,
                                    _ => roleType
                                };
                            }

                            if (Options.EveryoneCanVent.GetBool() && (roleType == RoleTypes.Crewmate || (Options.OverrideOtherCrewBasedRoles.GetBool() && roleType is RoleTypes.Scientist or RoleTypes.Detective or RoleTypes.Noisemaker or RoleTypes.Tracker)))
                                roleType = RoleTypes.Engineer;

                            StoragedData[playerId] = roleType;
                            doneIds.Add(playerId);

                            foreach (PlayerControl target in Main.EnumeratePlayerControls())
                            {
                                try
                                {
                                    if (RoleResult.TryGetValue(target.PlayerId, out CustomRoles targetRole) && targetRole.IsDesyncRole() && !target.IsHost()) continue;
                                    RoleMap[(target.PlayerId, playerId)] = (roleType, role);
                                }
                                catch (Exception e) { Utils.ThrowException(e); }
                            }

                            if (playerId != PlayerControl.LocalPlayer.PlayerId)
                            {
                                // canOverride should be false for the host during assign
                                player.SetRole(roleType, false);
                            }

                            Logger.Info($"Set original role type => {player.GetRealName()}: {role} => {role.GetRoleTypes()}", "AssignNormalRoles");
                        }
                        catch (Exception e) { Utils.ThrowException(e); }
                    }
                }
                catch (Exception e) { Utils.ThrowException(e); }

                try
                {
                    foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                    {
                        try
                        {
                            if (!doneIds.Contains(pc.PlayerId))
                            {
                                StoragedData[pc.PlayerId] = RoleTypes.Crewmate;

                                foreach (PlayerControl target in Main.EnumeratePlayerControls())
                                {
                                    try
                                    {
                                        // desync 役職の seer には Crewmate 表を被せない (見え方が別途組まれているため)。
                                        // ただしホストは例外で被せる — その例外が seer==target (自己エントリ) にも効いてしまうと、
                                        // AssignDesyncRole が書いたホスト自身の実基底 (Shapeshifter/Phantom) が Crewmate に潰れ、
                                        // SetRoleSelf が陣営不整合を Impostor へ矯正した結果ホストだけ能力ボタンが消える
                                        // (WaveCannon 2026-08-20 実機。ログの "from role: CrewmateEndKnot" がこの上書きの痕跡)。
                                        if (RoleResult.TryGetValue(target.PlayerId, out CustomRoles targetRole) && targetRole.IsDesyncRole() && (!target.IsHost() || target.PlayerId == pc.PlayerId)) continue;
                                        RoleMap[(target.PlayerId, pc.PlayerId)] = (RoleTypes.Crewmate, CustomRoles.CrewmateEndKnot);
                                    }
                                    catch (Exception e) { Utils.ThrowException(e); }
                                }
                            }
                        }
                        catch (Exception e) { Utils.ThrowException(e); }
                    }
                }
                catch (Exception e) { Utils.ThrowException(e); }
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        public static void SendRpcForNormal()
        {
            foreach ((byte targetId, CustomRpcSender sender) in Senders)
            {
                try
                {
                    PlayerControl target = Utils.GetPlayerById(targetId);
                    if (OverriddenSenderList.Contains(sender)) continue;

                    if (sender.CurrentState != CustomRpcSender.State.InRootMessage) throw new InvalidOperationException("A CustomRpcSender had Invalid State.");

                    foreach ((byte seerId, RoleTypes roleType) in StoragedData)
                    {
                        try
                        {
                            if (targetId == seerId || targetId == PlayerControl.LocalPlayer.PlayerId) continue;

                            PlayerControl seer = Utils.GetPlayerById(seerId);
                            if (seer == null || target == null) continue;

                            int targetClientId = target.OwnerId;
                            if (targetClientId == -1) continue;

                            if (sender.RpcSetRole(seer, roleType, targetClientId, false))
                                SenderRpcCount[sender] = SenderRpcCount.GetValueOrDefault(sender) + 1;
                        }
                        catch (Exception e) { Utils.ThrowException(e); }
                    }

                    sender.EndMessage();
                }
                catch (Exception e) { Utils.ThrowException(e); }
            }
        }

        public static void Release()
        {
            try
            {
                BlockSetRole = false;

                // Budget gate: the proven kick fires on THIS burst. Log its size (before SetRoleSelf adds
                // the smaller self-role pass) so a real game can show whether it stays under the official
                // server's ~23 reliable-RPC/sec budget without needing a full 13-player official lobby.
                if (RecordSetRoles)
                    Logger.Info($"Release burst = {SetRoleLog.Count} SetRole RPCs (broadcast={SetRoleLog.Count(x => x.TargetClientId < 0)}), server={GameStates.CurrentServerType}, clients={Main.EnumeratePlayerControls().Count(x => x.OwnerId >= 0)}", "SetRoleBurst");

                // Default: flush every sender in this frame, like upstream. Pacing this burst through
                // DataFlagRateLimiter stretched the flushes over ~N²/23 seconds, so at 10+ players
                // SetRoleSelf (sent ~2s later, bypassing the limiter) overtook the still-queued role
                // tables on the wire — vanilla clients that receive their own role before everyone
                // else's black-screen before the intro (10人以上で必ず暗転, 2026-07-16). The packet-rate
                // kick theory behind the pacing was refuted the same day (no-kick windows at 258 pkts/10s),
                // and PacketRateGate now smooths all reliable sends in one FIFO without reordering.
                // Rollback bit: create EndKnot_DATA/pace_setrole.txt to restore the old pacing.
                bool pace = PaceReleaseBurst();

                foreach (CustomRpcSender sender in Senders.Values)
                {
                    try
                    {
                        if (pace)
                        {
                            CustomRpcSender captured = sender;
                            int calls = SenderRpcCount.GetValueOrDefault(captured);

                            // cleanup: drop 時 (切断等) は送信せず pooled writer だけ回収する
                            DataFlagRateLimiter.Enqueue(() => captured.SendMessage(), SendOption.Reliable, calls, cleanup: () => captured.SendMessage(dispose: true));
                        }
                        else
                            sender.SendMessage();
                    }
                    catch (Exception e) { Utils.ThrowException(e); }
                }

                if (pace) Logger.Warn("pace_setrole.txt present: Release burst is being paced through DataFlagRateLimiter (known to black-screen 10+ player lobbies)", "SetRoleBurst");
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        private static bool PaceReleaseBurst()
        {
            try { return System.IO.File.Exists($"{Main.DataPath}/EndKnot_DATA/pace_setrole.txt"); }
            catch { return false; }
        }

        // Logs the assignment burst's SetRole RPC count (budget gate) and each client's reconstructed
        // effective view (correctness gate). Reading these from a real multi-client game tells us
        // whether the burst stays under the official-server ~23 RPC/sec budget and whether a later
        // collapse change is behavior-preserving (diff the per-client views across builds).
        private static void DumpAssignmentInstrumentation()
        {
            try
            {
                if (!RecordSetRoles) return;
                RecordSetRoles = false;

                int total = SetRoleLog.Count;
                int broadcasts = SetRoleLog.Count(x => x.TargetClientId < 0);
                int perClient = total - broadcasts;

                Logger.Info($"total SetRole RPCs={total} (broadcast={broadcasts}, per-client={perClient}), server={GameStates.CurrentServerType}, clients={Main.EnumeratePlayerControls().Count(x => x.OwnerId >= 0)}", "SetRoleBurst");

                // Reconstruct each client's effective view (last-write-wins, in send order).
                var view = new Dictionary<int, Dictionary<byte, ushort>>();

                foreach ((byte player, ushort role, int targetClientId) in SetRoleLog)
                {
                    if (targetClientId < 0)
                    {
                        foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                        {
                            int cid = pc.OwnerId;
                            if (cid < 0) continue;
                            if (!view.TryGetValue(cid, out Dictionary<byte, ushort> m)) view[cid] = m = [];
                            m[player] = role;
                        }
                    }
                    else
                    {
                        if (!view.TryGetValue(targetClientId, out Dictionary<byte, ushort> m)) view[targetClientId] = m = [];
                        m[player] = role;
                    }
                }

                foreach ((int cid, Dictionary<byte, ushort> m) in view.OrderBy(x => x.Key))
                {
                    string s = string.Join(",", m.OrderBy(x => x.Key).Select(x => $"{x.Key}:{(RoleTypes)x.Value}"));
                    Logger.Info($"client {cid} sees => {s}", "SetRoleBurst");
                }

                SetRoleLog.Clear();
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        public static void EndReplace()
        {
            try
            {
                // Runs after SetRoleSelf (1174), so the log now holds the full assignment SetRole pass
                // (Release burst + per-client desync + self-roles). Dump the reconstructed per-client views.
                DumpAssignmentInstrumentation();

                Senders = null;
                OverriddenSenderList = null;
                StoragedData = null;
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        public static void SetActualSelfRolesAfterOverride()
        {
            List<string> resent = [];

            foreach ((byte id, RoleTypes roleTypes) in OverriddenTeamRevealScreen)
            {
                PlayerControl pc = id.GetPlayer();
                if (pc == null || !pc.IsAlive()) continue;

                int targetClientId = pc.OwnerId;
                if (targetClientId == -1) continue;

                RoleTypes actualRoleType = BasisChangingAddons.FindFirst(x => x.Value.Contains(id), out KeyValuePair<CustomRoles, List<byte>> kvp)
                    ? kvp.Key switch
                    {
                        CustomRoles.Bloodlust when roleTypes is RoleTypes.Crewmate or RoleTypes.Engineer or RoleTypes.Scientist or RoleTypes.Tracker or RoleTypes.Noisemaker => RoleTypes.Impostor,
                        CustomRoles.Nimble when roleTypes is RoleTypes.Crewmate or RoleTypes.Scientist or RoleTypes.Noisemaker or RoleTypes.Tracker => RoleTypes.Engineer,
                        CustomRoles.Physicist when roleTypes == RoleTypes.Crewmate => RoleTypes.Scientist,
                        CustomRoles.Finder when roleTypes is RoleTypes.Crewmate or RoleTypes.Scientist or RoleTypes.Noisemaker => RoleTypes.Tracker,
                        CustomRoles.Noisy when roleTypes == RoleTypes.Crewmate => RoleTypes.Noisemaker,
                        CustomRoles.Examiner when roleTypes is RoleTypes.Crewmate or RoleTypes.Scientist or RoleTypes.Noisemaker => RoleTypes.Detective,
                        CustomRoles.Venom when roleTypes == RoleTypes.Impostor => RoleTypes.Viper,
                        _ => roleTypes
                    }
                    : roleTypes;

                pc.RpcSetRoleDesync(actualRoleType, targetClientId);
                resent.Add($"{pc.GetRealName()}(id {id})→{actualRoleType}");

                LateTask.New(() =>
                {
                    pc.RpcResetAbilityCooldown();
                    // エアシップではもう湧いた時の分が始まっていて、この後に始め直す所が無いので、同じ秒数で入れ直す
                    pc.SetKillCooldown(IntroCutsceneDestroyPatch.FirstKillCooldown(pc));
                }, 0.2f, log: false);
            }

            // T2Probe: intro の陣営発表画面で表示用役職に差し替えられていたプレイヤーへの実役職再送 (暗転被害者との突合用)
            Logger.Info($"self-role override resend: {(resent.Count > 0 ? string.Join(", ", resent) : "(none)")}", "T2Probe");

            OverriddenTeamRevealScreen = null;
        }
    }
}

// 途中抜けの罰点は Epic/Steam/他の mod と同じ保存データに残る。罰点を足す側 (バニラや他の mod) が試合の途中で閉じられた分が
// 残っていると、試合開始で 0 に戻す前のロビー作成で「故意に接続を切ると…」が出て部屋を作れない。保存値を書き換えても
// 起動中の読み込みで戻ることがあるので、参加制限の判定そのものを外す
[HarmonyPatch(typeof(AmongUs.Data.Player.PlayerBanData), nameof(AmongUs.Data.Player.PlayerBanData.IsBanned), MethodType.Getter)]
internal static class PlayerBanDataIsBannedPatch
{
    public static void Postfix(ref bool __result)
    {
        __result = false;
    }
}
