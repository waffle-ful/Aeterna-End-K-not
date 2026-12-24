using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using AmongUs.GameOptions;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using EndKnot.Gamemodes;
using EndKnot.Modules;
using EndKnot.Patches;
using EndKnot.Roles;
using HarmonyLib;
using Hazel;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppSystem.Collections;
using Il2CppSystem.Collections.Generic;
using UnityEngine;
using static EndKnot.Translator;

namespace EndKnot;

// Patch for non-host modded clients to ensure that the intro cutscene is shown correctly
// and GameStates.InGame is set to true
[HarmonyPatch]
static class ShowRoleMoveNextPatch
{
    public static MethodBase TargetMethod()
    {
        return Utils.GetStateMachineMoveNext<IntroCutscene>(nameof(IntroCutscene.ShowRole));
    }
    
    public static void Postfix(Il2CppObjectBase __instance, ref bool __result)
    {
        var wrapper = new StateMachineWrapper<IntroCutscene>(__instance);
        
        if (wrapper.GetField<int>("__1__state") != 1 || !__result) return;

        GameStates.InGame = true;
        // イントロ (役職リビール) 開始 = ロード完了。全クライアント共通で通る唯一のフックなので
        // ここでローディング動画を閉じる (ホスト側 CoShowIntro 内の Hide と冪等に共存)。
        EndKnot.Modules.Media.LoadingScreenVideo.Hide();
        SetUpRoleTextPatch.Postfix(wrapper.Instance);
    }
}

// For some reason, IntroCutScene.ShowRole is not called in the base game with this exact same code,
// so we need to patch HudManager.CoShowIntro for the host entirely to ensure that the intro is shown correctly
[HarmonyPatch(typeof(HudManager), nameof(HudManager.CoShowIntro))]
static class CoShowIntroPatch
{
    public static bool Prefix(HudManager __instance, ref IEnumerator __result)
    {
        // CoShowIntro 開始 = ロード完了。「シーッ」(ShowEmblem) が動画に覆われないよう、
        // ホスト/非ホスト共通で通るガード前のここで閉じる (後続の Hide は冪等な安全網)。
        EndKnot.Modules.Media.LoadingScreenVideo.Hide();

        if (!AmongUsClient.Instance.AmHost || !GameStates.IsModHost) return true;

        Utils.SetupLongRoleDescriptions();

        LateTask.New(() =>
        {
            try
            {
                if (!(AmongUsClient.Instance.IsGameOver || GameStates.IsLobby || GameEndChecker.Ended))
                {
                    ShipStatusBeginPatch.RolesIsAssigned = true;

                    // Assign tasks after assigning all roles, as it should be
                    ShipStatus.Instance.Begin();

                    GameOptionsSender.AllSenders.Clear();
                    foreach (PlayerControl pc in Main.EnumeratePlayerControls()) GameOptionsSender.AllSenders.Add(new PlayerGameOptionsSender(pc));
                }
            }
            catch { Logger.Warn($"Game ended? {AmongUsClient.Instance.IsGameOver || GameStates.IsLobby || GameEndChecker.Ended}", "ShipStatus.Begin"); }
        }, 4f, "Assign Tasks");

        __result = CoShowIntro().WrapToIl2Cpp();
        return false;

        System.Collections.IEnumerator CoShowIntro()
        {
            while (!ShipStatus.Instance || !HudManager.InstanceExists) yield return null;

            GameStates.InGame = true;

            __instance.IsIntroDisplayed = true;
            __instance.LobbyTimerExtensionUI.HideAll();
            __instance.SetMapAndInfoButtonsEnabled(false);
            __instance.FullScreen.transform.localPosition = new Vector3(0.0f, 0.0f, -250f);

            yield return __instance.ShowEmblem(true);
            System.Collections.IEnumerator coBegin = CoBegin(Object.Instantiate(__instance.IntroPrefab, __instance.transform));
            while (coBegin.MoveNext()) yield return coBegin.Current;

            PlayerControl.LocalPlayer.SetKillTimer(10f);
            ShipStatus.Instance.Systems[SystemTypes.Sabotage].CastFast<SabotageSystemType>().SetInitialSabotageCooldown();

            if (ShipStatus.Instance.Systems.TryGetValue(SystemTypes.Doors, out ISystemType systemType) && systemType.TryCast<IDoorSystem>() != null)
                systemType.CastFast<IDoorSystem>().SetInitialSabotageCooldown();

            yield return ShipStatus.Instance.PrespawnStep();
            PlayerControl.LocalPlayer.AdjustLighting();
            EndKnot.Modules.Media.LoadingScreenVideo.Hide();
            yield return __instance.CoFadeFullScreen(Color.black, Color.clear);
            __instance.FullScreen.transform.localPosition = new Vector3(0.0f, 0.0f, -500f);
            __instance.IsIntroDisplayed = false;
            __instance.SetMapAndInfoButtonsEnabled(true);
            __instance.SetHudActive(true);
            __instance.CrewmatesKilled.gameObject.SetActive(GameManager.Instance.ShowCrewmatesKilled());
            GameManager.Instance.StartGame();
            
            RPC.RpcVersionCheck();
        }

        System.Collections.IEnumerator CoBegin(IntroCutscene introCutscene)
        {
            Logger.Info("IntroCutscene :: CoBegin() :: Starting intro cutscene", "BASE GAME LOGGER");

            SoundManager.Instance.PlaySound(introCutscene.IntroStinger, false);

            introCutscene.LogPlayerRoleData();
            introCutscene.HideAndSeekPanels.SetActive(false);
            introCutscene.CrewmateRules.SetActive(false);
            introCutscene.ImpostorRules.SetActive(false);
            introCutscene.ImpostorName.gameObject.SetActive(false);
            introCutscene.ImpostorTitle.gameObject.SetActive(false);

            List<PlayerControl> show = IntroCutscene.SelectTeamToShow((Func<NetworkedPlayerInfo, bool>)(pcd => !PlayerControl.LocalPlayer.Data.Role.IsImpostor || pcd.Role.TeamType == PlayerControl.LocalPlayer.Data.Role.TeamType));

            if (show == null || show.Count < 1)
            {
                Logger.Error("IntroCutscene :: CoBegin() :: teamToShow is EMPTY or NULL", "BASE GAME LOGGER");
                show = new List<PlayerControl>(1);
                show.Add(PlayerControl.LocalPlayer);
            }

            if (PlayerControl.LocalPlayer.Data.Role.IsImpostor)
                introCutscene.ImpostorText.gameObject.SetActive(false);
            else
            {
                int adjustedNumImpostors = GameManager.Instance.LogicOptions.GetAdjustedNumImpostors(GameData.Instance.PlayerCount);
                introCutscene.ImpostorText.text = adjustedNumImpostors == 1 ? TranslationController.Instance.GetString(StringNames.NumImpostorsS) : TranslationController.Instance.GetString(StringNames.NumImpostorsP, adjustedNumImpostors);
                introCutscene.ImpostorText.text = introCutscene.ImpostorText.text.Replace("[FF1919FF]", "<color=#FF1919FF>");
                introCutscene.ImpostorText.text = introCutscene.ImpostorText.text.Replace("[]", "</color>");
            }

            yield return introCutscene.ShowTeam(show, 3f);
            yield return introCutscene.ShowRole();

            ShipStatus.Instance.StartSFX();
            Object.Destroy(introCutscene.gameObject);
        }
    }
}

//[HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.ShowRole))]
internal static class SetUpRoleTextPatch
{
    public static bool IsInIntro;

    public static void Postfix(IntroCutscene __instance)
    {
        IsInIntro = false;

        PlayerControl lp = PlayerControl.LocalPlayer;

        Main.Instance.StartCoroutine(LogGameInfo());

        switch (Options.CurrentGameMode)
        {
            case CustomGameMode.SoloPVP:
            {
                Color color = HtmlColor.TryParse("#f55252", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("SoloPVP");
                __instance.RoleText.color = Utils.GetRoleColor(lp.GetCustomRole());
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = lp.GetRoleInfo();
                break;
            }
            case CustomGameMode.FFA:
            {
                Color color = HtmlColor.TryParse("#00ffff", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("Killer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("KillerInfo");
                break;
            }
            case CustomGameMode.StopAndGo:
            {
                Color color = HtmlColor.TryParse("#00ffa5", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("StopAndGo");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("TaskerInfo");
                break;
            }
            case CustomGameMode.HotPotato:
            {
                Color color = HtmlColor.TryParse("#e8cd46", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("HotPotato");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("PotatoInfo");
                break;
            }
            case CustomGameMode.Speedrun:
            {
                Color color = Utils.GetRoleColor(CustomRoles.Speedrunner);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("Runner");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("RunnerInfo");
                break;
            }
            case CustomGameMode.CaptureTheFlag:
            {
                Color color = HtmlColor.TryParse("#1313c2", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("CTFPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("CTFPlayerInfo");
                break;
            }
            case CustomGameMode.NaturalDisasters:
            {
                Color color = HtmlColor.TryParse("#03fc4a", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("NDPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("NDPlayerInfo");
                break;
            }
            case CustomGameMode.RoomRush:
            {
                Color color = HtmlColor.TryParse("#ffab1b", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("RRPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("RRPlayerInfo");
                break;
            }
            case CustomGameMode.KingOfTheZones:
            {
                Color color = HtmlColor.TryParse("#ff0000", out Color c) ? c : new(255, 255, 255, 255);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("KOTZPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("KOTZPlayerInfo");
                break;
            }
            case CustomGameMode.Quiz:
            {
                Color color = Utils.GetRoleColor(CustomRoles.QuizMaster);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("QuizPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("QuizPlayerInfo");
                break;
            }
            case CustomGameMode.TheMindGame:
            {
                Color color = Color.yellow;
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("TMGPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("TMGPlayerInfo");
                break;
            }
            case CustomGameMode.BedWars:
            {
                Color color = Utils.GetRoleColor(CustomRoles.BedWarsPlayer);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("BedWarsPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("BedWarsPlayerInfo");
                break;
            }
            case CustomGameMode.Deathrace:
            {
                Color color = Utils.GetRoleColor(CustomRoles.Racer);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("Racer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("RacerInfo");
                break;
            }
            case CustomGameMode.Mingle:
            {
                Color color = Utils.GetRoleColor(CustomRoles.MinglePlayer);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("MinglePlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("MinglePlayerInfo");
                break;
            }
            case CustomGameMode.Snowdown:
            {
                Color color = Utils.GetRoleColor(CustomRoles.SnowdownPlayer);
                __instance.YouAreText.transform.gameObject.SetActive(false);
                __instance.RoleText.text = GetString("SnowdownPlayer");
                __instance.RoleText.color = color;
                __instance.RoleBlurbText.color = color;
                __instance.RoleBlurbText.text = GetString("SnowdownPlayerInfo");
                break;
            }
            default:
            {
                CustomRoles role = lp.GetCustomRole();

                var s = Main.PlayerStates[lp.PlayerId].SubRoles;

                // Amnesia本人は自分の本当の役職を自覚できない — イントロ画面も陣営の総称ロールで見せる。
                CustomRoles amnesiaShown = CustomRoles.NotAssigned;
                bool amnesiaConcealed = Amnesia.TryGetConcealedRole(lp.PlayerId, out amnesiaShown);
                CustomRoles displayRole = amnesiaConcealed ? amnesiaShown : role;

                if (!role.IsVanilla())
                {
                    __instance.YouAreText.color = Utils.GetRoleColor(displayRole);
                    __instance.RoleText.text = Utils.GetRoleName(displayRole);
                    __instance.RoleText.color = Utils.GetRoleColor(displayRole);
                    __instance.RoleBlurbText.color = Utils.GetRoleColor(displayRole);
                    __instance.RoleBlurbText.text = amnesiaConcealed
                        ? GetString($"{displayRole}Info")
                        : (s.Count > 0 ? "<size=50%>" : string.Empty) + lp.GetRoleInfo() + (s.Count > 0 ? "</size>" : string.Empty);
                }

                foreach (CustomRoles subRole in s)
                {
                    if (role is CustomRoles.LovingCrewmate or CustomRoles.LovingImpostor && subRole == CustomRoles.Lovers) continue;
                    if (amnesiaConcealed && subRole == CustomRoles.Amnesia) continue;
                    __instance.RoleBlurbText.text += "\n<size=30%>" + Utils.ColorString(Utils.GetRoleColor(subRole), GetString($"{subRole}Info"));
                }

                __instance.RoleText.text += Utils.GetSubRolesText(lp.PlayerId, false, true);
                break;
            }
        }

        if (!AmongUsClient.Instance.AmHost)
        {
            LateTask.New(() =>
            {
                if (AmongUsClient.Instance.IsGameOver || GameStates.IsLobby || lp == null) return;
                if (Main.AllPlayerNames.TryGetValue(lp.PlayerId, out string realName)) lp.SetName(realName);
            }, 1f, "Reset Name For Modded Client");
        }
        
        ShowHostMeetingPatch.ShowRole_Postfix();
    }

    // 直近にフル出力した設定ダンプのハッシュ (プロセス内比較のみなので string の既定ハッシュで足りる)。null = 未出力。
    private static int? LastLoggedSettingsHash;

    private static System.Collections.IEnumerator LogGameInfo()
    {
        StringBuilder sb = new("\n");

        yield return null;

        sb.Append("------------Display Names------------\n");

        foreach (PlayerControl pc in Main.EnumeratePlayerControls())
        {
            sb.Append($"{(pc.AmOwner ? "[*]" : string.Empty),-3}{pc.PlayerId,-2}:{pc.name.PadRightV2(20)}:{pc.cosmetics.nameText.text.Trim()} ({Palette.ColorNames[pc.Data.DefaultOutfit.ColorId].ToString().Replace("Color", string.Empty)})\n");
            pc.cosmetics.nameText.text = pc.name;
        }

        yield return null;

        sb.Append("------------Roles------------\n");

        foreach (PlayerControl pc in Main.EnumeratePlayerControls())
            sb.Append($"{(pc.AmOwner ? "[*]" : string.Empty),-3}{pc.PlayerId,-2}:{pc.Data?.PlayerName?.PadRightV2(20)}:{pc.GetAllRoleName().RemoveHtmlTags().Replace("\n", " + ")}\n");

        yield return null;

        sb.Append("------------Platforms------------\n");

        foreach (PlayerControl pc in Main.EnumeratePlayerControls())
        {
            try
            {
                string text = pc.AmOwner ? "[*]" : "   ";
                text += $"{pc.PlayerId,-2}:{pc.Data?.PlayerName?.PadRightV2(20)}:{pc.GetClient()?.PlatformData?.Platform.ToString().Replace("Standalone", string.Empty),-11}";

                if (Main.PlayerVersion.TryGetValue(pc.PlayerId, out PlayerVersion pv))
                    text += $":Mod({pv.forkId}/{pv.version}:{pv.tag})";
                else
                    text += ":Vanilla";

                sb.Append(text + "\n");
            }
            catch (Exception ex) { Logger.Exception(ex, "Platform"); }
        }

        yield return null;

        // 設定ダンプは1回 ~95KB あり、log.html の 4MB ローテ (→自動 DumpLog) を約3試合ごとに起こす主因だった。
        // 前試合から設定値が変わっていなければ文字列構築ごとスキップし、1行の印だけ残す。
        string vanillaSettings = GameOptionsManager.Instance.CurrentGameOptions.ToHudString(GameData.Instance ? GameData.Instance.PlayerCount : 10);

        var hc = new HashCode();
        hc.Add(vanillaSettings);

        foreach (OptionItem oi in OptionItem.AllOptions)
        {
            hc.Add(oi.Id);
            hc.Add(oi.CurrentValue);
        }

        int settingsHash = hc.ToHashCode();

        if (settingsHash == LastLoggedSettingsHash)
            sb.Append("------------Settings unchanged from previous game (dump skipped)------------\n");
        else
        {
            LastLoggedSettingsHash = settingsHash;

            sb.Append("------------Vanilla Settings------------\n");

            foreach (string t in vanillaSettings.Split("\r\n")[1..])
                sb.Append(t + "\n");

            yield return null;

            sb.Append("------------Modded Settings------------\n");

            string disabledRoleStr = GetString("Rate0");
            var i = 0;

            foreach ((TabGroup tab, OptionItem[] options) in Options.GroupedOptions)
            {
                sb.Append($"\n----{GetString($"TabGroup.{tab}")}----\n");

                foreach (OptionItem o in options)
                {
                    if (!o.IsCurrentlyHidden() && (o.Parent == null ? !o.GetString().Equals(disabledRoleStr) : AllParentsEnabled(o)))
                        sb.Append($"{(o.Parent == null ? o.GetName(true, true).RemoveHtmlTags().PadRightV2(40) : $"┗ {o.GetName(true, true).RemoveHtmlTags()}".PadRightV2(41))}:{o.GetString().RemoveHtmlTags()}\n");

                    if (i++ > 20)
                    {
                        yield return null;
                        i = 0;
                    }

                    continue;

                    bool AllParentsEnabled(OptionItem oi)
                    {
                        if (oi.Parent == null) return true;
                        return oi.Parent.GetBool() && AllParentsEnabled(oi.Parent);
                    }
                }
            }
        }

        sb.Append("-------------Other Information-------------\n");
        sb.Append($"Number of players: {PlayerControl.AllPlayerControls.Count}\n");
        sb.Append($"Game mode: {GetString(Options.CurrentGameMode.ToString())}\n");
        sb.Append($"Map: {Main.CurrentMap}\n");
        sb.Append($"Server: {Utils.GetRegionName()}");

        yield return null;

        Logger.Info(sb.ToString(), "GameInfo", multiLine: true);
    }
}

[HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.BeginCrewmate))]
internal static class BeginCrewmatePatch
{
    public static bool Prefix(IntroCutscene __instance, ref List<PlayerControl> teamToDisplay)
    {
        CustomRoles role = PlayerControl.LocalPlayer.GetCustomRole();

        if (PlayerControl.LocalPlayer.Is(CustomRoleTypes.Neutral) && !role.IsMadmate())
        {
            teamToDisplay = new();
            teamToDisplay.Add(PlayerControl.LocalPlayer);

            byte id = PlayerControl.LocalPlayer.PlayerId;

            switch (Main.PlayerStates[id].Role)
            {
                case Lawyer:
                    teamToDisplay.Add(Utils.GetPlayerById(Lawyer.Target[id]));
                    break;
                case Executioner:
                    teamToDisplay.Add(Utils.GetPlayerById(Executioner.Target[id]));
                    break;
            }
        }
        else if (PlayerControl.LocalPlayer.IsMadmate())
        {
            teamToDisplay = new();
            teamToDisplay.Add(PlayerControl.LocalPlayer);
            __instance.BeginImpostor(teamToDisplay);
            __instance.BackgroundBar.material.color = Palette.ImpostorRed;
            return false;
        }
        else if (role.IsCoven())
        {
            teamToDisplay = new();

            foreach (PlayerControl pc in Main.CachedAllPlayerControls())
            {
                if (pc.Is(Team.Coven))
                    teamToDisplay.Add(pc);
            }
        }

        if (role == CustomRoles.LovingCrewmate || PlayerControl.LocalPlayer.Is(CustomRoles.Lovers))
        {
            teamToDisplay = new();
            teamToDisplay.Add(PlayerControl.LocalPlayer);
            teamToDisplay.Add(Lovers.GetPartner(PlayerControl.LocalPlayer.PlayerId));
        }
        else if (role == CustomRoles.LovingImpostor) teamToDisplay.Add(Lovers.GetPartner(PlayerControl.LocalPlayer.PlayerId));

        if (CustomTeamManager.EnabledCustomTeams.Count > 0)
        {
            CustomTeamManager.CustomTeam team = CustomTeamManager.GetCustomTeam(PlayerControl.LocalPlayer.PlayerId);

            if (team != null)
            {
                teamToDisplay = new();

                foreach (PlayerControl pc in Main.CachedAllPlayerControls())
                {
                    if (CustomTeamManager.AreInSameCustomTeam(pc.PlayerId, PlayerControl.LocalPlayer.PlayerId))
                        teamToDisplay.Add(pc);
                }
            }
        }

        if (Options.CurrentGameMode == CustomGameMode.FFA && FreeForAll.FFATeamMode.GetBool() && FreeForAll.PlayerTeams.TryGetValue(PlayerControl.LocalPlayer.PlayerId, out int ffaTeam))
        {
            teamToDisplay = new();

            foreach (PlayerControl pc in Main.CachedAllPlayerControls())
            {
                if (FreeForAll.PlayerTeams.TryGetValue(pc.PlayerId, out int team) && team == ffaTeam)
                    teamToDisplay.Add(pc);
            }
        }

        return true;
    }

    public static void Postfix(IntroCutscene __instance, ref List<PlayerControl> teamToDisplay)
    {
        CustomRoles role = PlayerControl.LocalPlayer.GetCustomRole();

        __instance.ImpostorText.gameObject.SetActive(false);

        if (PlayerControl.LocalPlayer.Is(CustomRoles.Bloodlust))
        {
            __instance.TeamTitle.text = GetString("TeamCrewmate");
            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.Bloodlust);
            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
            __instance.ImpostorText.gameObject.SetActive(true);
            __instance.ImpostorText.text = GetString("SubText.Bloodlust");
        }
        else
        {
            switch (role)
            {
                case CustomRoles.LovingCrewmate or CustomRoles.LovingImpostor:
                {
                    __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(role);
                    PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(role.GetRoleTypes());
                    byte otherLoverId = Lovers.GetPartner(PlayerControl.LocalPlayer.PlayerId).PlayerId;
                    __instance.ImpostorText.gameObject.SetActive(true);
                    __instance.ImpostorText.text = string.Format(GetString($"SubText.{role}"), otherLoverId.ColoredPlayerName());
                    break;
                }
                case CustomRoles.DoubleAgent:
                {
                    __instance.TeamTitle.text = GetString("TeamImpostor");
                    __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(140, 255, 255, byte.MaxValue);
                    PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Impostor);
                    __instance.ImpostorText.gameObject.SetActive(true);
                    __instance.ImpostorText.text = GetString("SubText.Crewmate");
                    break;
                }
                default:
                {
                    switch (role.GetCustomRoleTypes())
                    {
                        case CustomRoleTypes.Impostor:
                        {
                            __instance.TeamTitle.text = GetString("TeamImpostor");
                            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(255, 25, 25, byte.MaxValue);
                            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Impostor);
                            __instance.ImpostorText.gameObject.SetActive(true);
                            __instance.ImpostorText.text = GetString("SubText.Impostor");
                            break;
                        }
                        case CustomRoleTypes.Crewmate:
                        {
                            __instance.TeamTitle.text = GetString("TeamCrewmate");
                            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(140, 255, 255, byte.MaxValue);
                            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Crewmate);
                            __instance.ImpostorText.gameObject.SetActive(true);
                            __instance.ImpostorText.text = GetString("SubText.Crewmate");
                            break;
                        }
                        case CustomRoleTypes.Neutral:
                        {
                            if (Options.UniqueNeutralRevealScreen.GetBool())
                            {
                                __instance.TeamTitle.text = GetString($"{role}");
                                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(role);
                                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                                __instance.ImpostorText.gameObject.SetActive(true);
                                __instance.ImpostorText.text = GetString($"{role}Info");
                            }
                            else
                            {
                                __instance.TeamTitle.text = GetString("TeamNeutral");
                                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(255, 171, 27, byte.MaxValue);
                                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                                __instance.ImpostorText.gameObject.SetActive(true);
                                __instance.ImpostorText.text = GetString("SubText.Neutral");
                            }

                            break;
                        }

                        case CustomRoleTypes.Coven:
                        {
                            __instance.TeamTitle.text = GetString("TeamCoven");
                            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Team.Coven.GetColor();
                            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Phantom);
                            __instance.ImpostorText.gameObject.SetActive(true);
                            __instance.ImpostorText.text = GetString("SubText.Coven");
                            break;
                        }
                    }

                    if (Lovers.GetPartner(PlayerControl.LocalPlayer.PlayerId) is { } otherLover && otherLover)
                    {
                        __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.Lovers);
                        byte otherLoverId = otherLover.PlayerId;
                        __instance.ImpostorText.gameObject.SetActive(true);
                        __instance.ImpostorText.DestroyTranslator();
                        __instance.ImpostorText.text = string.Format(GetString("SubText.LovingCrewmate"), otherLoverId.ColoredPlayerName());
                    }

                    break;
                }
            }
        }

        try
        {
            PlayerControl.LocalPlayer.Data.Role.IntroSound = role switch
            {
                CustomRoles.Battery or
                    CustomRoles.Bomber or
                    CustomRoles.Nuker or
                    CustomRoles.Sapper or
                    CustomRoles.Replay or
                    CustomRoles.Terrorist
                    => ShipStatus.Instance.CommonTasks.FirstOrDefault(task => task.TaskType == TaskTypes.FixWiring)?.MinigamePrefab.OpenSound,

                CustomRoles.Dictator or
                    CustomRoles.Mayor or
                    CustomRoles.Swapper
                    => HudManager.Instance.Chat.messageSound,

                CustomRoles.AntiAdminer or
                    CustomRoles.Sensor or
                    CustomRoles.Telecommunication
                    => HudManager.Instance.Chat.warningSound,

                CustomRoles.Snitch or
                    CustomRoles.Speedrunner or
                    CustomRoles.Workaholic
                    => HudManager.Instance.TaskCompleteSound,

                CustomRoles.Bestower or
                    CustomRoles.Helper
                    => HudManager.Instance.TaskUpdateSound,

                    CustomRoles.TimeThief
                    => HudManager.Instance.LobbyTimerExtensionUI.lobbyTimerPopUpSound,

                CustomRoles.Doorjammer or
                    CustomRoles.Inhibitor or
                    CustomRoles.Mechanic or
                    CustomRoles.Provocateur or
                    CustomRoles.Saboteur or
                    CustomRoles.SecurityGuard or
                    CustomRoles.Technician
                    => ShipStatus.Instance.SabotageSound,

                CustomRoles.KillingMachine or
                    CustomRoles.NiceGuesser or
                    CustomRoles.Vigilante or
                    CustomRoles.Veteran
                    => PlayerControl.LocalPlayer.KillSfx,

                CustomRoles.Chameleon or
                    CustomRoles.Drainer or
                    CustomRoles.Swooper or
                    CustomRoles.Wraith
                    => PlayerControl.LocalPlayer.MyPhysics.ImpostorDiscoveredSound,

                CustomRoles.Addict or
                    CustomRoles.Ventguard
                    => ShipStatus.Instance.VentEnterSound,

                CustomRoles.MeetingManager or
                    CustomRoles.NiceEraser or
                    CustomRoles.Inspector or
                    CustomRoles.President or
                    CustomRoles.TimeManager
                    => MeetingHud.Instance.VoteLockinSound,

                CustomRoles.Altruist or
                    CustomRoles.Demolitionist or
                    CustomRoles.Disperser or
                    CustomRoles.Grenadier or
                    CustomRoles.Miner or
                    CustomRoles.TimeMaster
                    => ShipStatus.Instance.VentMoveSounds.FirstOrDefault(),

                CustomRoles.Chronomancer or
                    CustomRoles.Tremor
                    => DestroyableSingleton<HnSImpostorScreamSfx>.Instance.HnSOtherImpostorTransformSfx,

                CustomRoles.Deputy or
                    CustomRoles.Sheriff
                    => DestroyableSingleton<HnSImpostorScreamSfx>.Instance.HnSOtherYeehawSfx,

                CustomRoles.Hater or
                    CustomRoles.Lawyer or
                    CustomRoles.Opportunist or
                    CustomRoles.Maguro or
                    CustomRoles.Supernova or
                    CustomRoles.Safecracker or
                    CustomRoles.Revolutionist
                    => GetIntroSound(RoleTypes.Crewmate),

                CustomRoles.Curser or
                    CustomRoles.Nightmare or
                    CustomRoles.Thief
                    => GetIntroSound(RoleTypes.Impostor),

                CustomRoles.Astral or
                    CustomRoles.Beacon or
                    CustomRoles.Pacifist or
                    CustomRoles.Medium or
                    CustomRoles.Observer or
                    CustomRoles.Spiritcaller or
                    CustomRoles.Spiritualist or
                    CustomRoles.Whisperer
                    => GetIntroSound(RoleTypes.GuardianAngel),

                CustomRoles.Engineer or
                    CustomRoles.EngineerEndKnot or
                    CustomRoles.Adventurer or
                    CustomRoles.Alchemist or
                    CustomRoles.CameraMan or
                    CustomRoles.Clerk or
                    CustomRoles.Dealer or
                    CustomRoles.Detour or
                    CustomRoles.Investor or
                    CustomRoles.Merchant or
                    CustomRoles.Sentinel or
                    CustomRoles.Sentry
                    => GetIntroSound(RoleTypes.Engineer),

                CustomRoles.Scientist or
                    CustomRoles.ScientistEndKnot or
                    CustomRoles.Aid or
                    CustomRoles.Doctor or
                    CustomRoles.Medic
                    => GetIntroSound(RoleTypes.Scientist),

                CustomRoles.Tracker
                    or CustomRoles.TrackerEndKnot
                    or CustomRoles.Captain
                    or CustomRoles.Catcher
                    or CustomRoles.Coroner
                    or CustomRoles.Druid
                    or CustomRoles.EvilTracker
                    or CustomRoles.Hacker
                    or CustomRoles.Scout
                    or CustomRoles.Lookout
                    => GetIntroSound(RoleTypes.Tracker),
                
                CustomRoles.Viper
                    or CustomRoles.ViperEndKnot
                    or CustomRoles.Beehive
                    or CustomRoles.Demon
                    or CustomRoles.Pelican
                    or CustomRoles.Scavenger
                    or CustomRoles.Spider
                    or CustomRoles.Vampire
                    or CustomRoles.Vulture
                    or CustomRoles.Wasp
                    => GetIntroSound(RoleTypes.Viper),
                
                CustomRoles.Detective
                    or CustomRoles.DetectiveEndKnot
                    or CustomRoles.Analyst
                    or CustomRoles.FortuneTeller
                    or CustomRoles.Enigma
                    or CustomRoles.Investigator
                    or CustomRoles.Forensic
                    or CustomRoles.Insight
                    or CustomRoles.Inquisitor
                    or CustomRoles.Inquirer
                    or CustomRoles.Leery
                    or CustomRoles.Mortician
                    or CustomRoles.Oracle
                     or CustomRoles.Witness
                    => GetIntroSound(RoleTypes.Detective),

                CustomRoles.Noisemaker
                    or CustomRoles.NoisemakerEndKnot
                    or CustomRoles.Markseeker
                    or CustomRoles.Soothsayer
                    or CustomRoles.Specter
                    or CustomRoles.SuperStar
                    or CustomRoles.Sunnyboy
                    or CustomRoles.Vacuum
                    => GetIntroSound(RoleTypes.Noisemaker),

                CustomRoles.Phantom
                    or CustomRoles.PhantomEndKnot
                    or CustomRoles.Ambusher
                    or CustomRoles.Exclusionary
                    or CustomRoles.Stalker
                    or CustomRoles.SoulCatcher
                    or CustomRoles.SoulCollector
                    or CustomRoles.SoulHunter
                    => GetIntroSound(RoleTypes.Phantom),

                CustomRoles.Shapeshifter
                    or CustomRoles.ShapeshifterEndKnot
                    or CustomRoles.Gambler
                    or CustomRoles.Mastermind
                    or CustomRoles.Morphling
                    or CustomRoles.Randomizer
                    or CustomRoles.Shiftguard
                    or CustomRoles.Wizard
                    => GetIntroSound(RoleTypes.Shapeshifter),

                _ => GetAudioClipFromCustomRoleType()
            };
        }
        catch (Exception ex)
        {
            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetAudioClipFromCustomRoleType();
            Logger.Warn($"Could not set intro sound\n{ex}", "IntroSound");
        }

        if (PlayerControl.LocalPlayer.Is(CustomRoles.GM))
        {
            __instance.TeamTitle.text = Utils.GetRoleName(role);
            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(role);
            PlayerControl.LocalPlayer.Data.Role.IntroSound = HudManager.Instance.TaskCompleteSound;
            __instance.ImpostorText.gameObject.SetActive(true);
            __instance.ImpostorText.text = GetString("SubText.GM");
        }

        if (PlayerControl.LocalPlayer.IsMadmate())
        {
            __instance.TeamTitle.text = GetString("TeamMadmate");
            __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(255, 25, 25, byte.MaxValue);
            PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Impostor);
            __instance.ImpostorText.gameObject.SetActive(true);
            __instance.ImpostorText.text = GetString("SubText.Madmate");
        }

        if (CustomTeamManager.EnabledCustomTeams.Count > 0)
        {
            CustomTeamManager.CustomTeam team = CustomTeamManager.GetCustomTeam(PlayerControl.LocalPlayer.PlayerId);

            if (team != null)
            {
                if (team.RoleRevealScreenTitle != "*") __instance.TeamTitle.text = team.RoleRevealScreenTitle;

                if (team.RoleRevealScreenBackgroundColor != "*" && HtmlColor.TryParse(team.RoleRevealScreenBackgroundColor, out Color bgColor)) __instance.TeamTitle.color = __instance.BackgroundBar.material.color = bgColor;

                __instance.ImpostorText.gameObject.SetActive(team.RoleRevealScreenSubtitle != "*");
                __instance.ImpostorText.text = team.RoleRevealScreenSubtitle;

                foreach (PlayerControl pc in Main.CachedAllPlayerControls())
                {
                    if (CustomTeamManager.AreInSameCustomTeam(pc.PlayerId, PlayerControl.LocalPlayer.PlayerId))
                        teamToDisplay.Add(pc);
                }
            }
        }

        switch (Options.CurrentGameMode)
        {
            case CustomGameMode.SoloPVP:
            {
                __instance.TeamTitle.text = GetString("Challenger");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(245, 82, 82, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = DestroyableSingleton<HnSImpostorScreamSfx>.Instance.HnSOtherImpostorTransformSfx;
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("ChallengerInfo");
                break;
            }
            case CustomGameMode.FFA:
            {
                __instance.TeamTitle.text = GetString("Killer");
                Color color = FreeForAll.PlayerTeams.TryGetValue(PlayerControl.LocalPlayer.PlayerId, out int team) && FreeForAll.TeamColors.TryGetValue(team, out var teamColorHex) && HtmlColor.TryParse(teamColorHex, out Color teamColor) ? teamColor : new(0, 255, 255, byte.MaxValue);
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = color;
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("KillerInfo");
                break;
            }
            case CustomGameMode.StopAndGo:
            {
                __instance.TeamTitle.text = GetString("StopAndGo");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(0, 255, 165, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("TaskerInfo");
                break;
            }
            case CustomGameMode.HotPotato:
            {
                __instance.TeamTitle.text = GetString("HotPotato");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(232, 205, 70, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Viper);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("PotatoInfo");
                break;
            }
            case CustomGameMode.Speedrun:
            {
                __instance.TeamTitle.text = GetString("Runner");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.Speedrunner);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Crewmate);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("RunnerInfo");
                break;
            }
            case CustomGameMode.HideAndSeek:
            {
                __instance.TeamTitle.text = GetString("HideAndSeek");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(52, 94, 235, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Phantom);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("SubText.HideAndSeek");
                break;
            }
            case CustomGameMode.CaptureTheFlag:
            {
                __instance.TeamTitle.text = $"<size=70%>{GetString("CTFPlayer")}</size>";
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(19, 19, 194, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Engineer);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("CTFPlayerInfo");
                break;
            }
            case CustomGameMode.NaturalDisasters:
            {
                __instance.TeamTitle.text = $"<size=70%>{GetString("NDPlayer")}</size>";
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(3, 252, 74, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Scientist);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("NDPlayerInfo");
                break;
            }
            case CustomGameMode.RoomRush:
            {
                __instance.TeamTitle.text = GetString("RRPlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(255, 171, 27, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Impostor);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("RRPlayerInfo");
                break;
            }
            case CustomGameMode.KingOfTheZones:
            {
                __instance.TeamTitle.text = $"<size=70%>{GetString("KOTZPlayer")}</size>";
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = new Color32(255, 0, 0, byte.MaxValue);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("KOTZPlayerInfo");
                break;
            }
            case CustomGameMode.Quiz:
            {
                __instance.TeamTitle.text = GetString("QuizPlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.QuizMaster);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Phantom);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("QuizPlayerInfo");
                break;
            }
            case CustomGameMode.TheMindGame:
            {
                __instance.TeamTitle.text = GetString("TMGPlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Color.yellow;
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Detective);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("TMGPlayerInfo");
                break;
            }
            case CustomGameMode.BedWars:
            {
                __instance.TeamTitle.text = GetString("BedWarsPlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.BedWarsPlayer);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Engineer);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("BedWarsPlayerInfo");
                break;
            }
            case CustomGameMode.Deathrace:
            {
                __instance.TeamTitle.text = GetString("Racer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.Racer);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Shapeshifter);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("RacerInfo");
                break;
            }
            case CustomGameMode.Mingle:
            {
                __instance.TeamTitle.text = GetString("MinglePlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.MinglePlayer);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Detective);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("MinglePlayerInfo");
                break;
            }
            case CustomGameMode.Snowdown:
            {
                __instance.TeamTitle.text = GetString("SnowdownPlayer");
                __instance.TeamTitle.color = __instance.BackgroundBar.material.color = Utils.GetRoleColor(CustomRoles.SnowdownPlayer);
                PlayerControl.LocalPlayer.Data.Role.IntroSound = GetIntroSound(RoleTypes.Detective);
                __instance.ImpostorText.gameObject.SetActive(true);
                __instance.ImpostorText.text = GetString("SnowdownPlayerInfo");
                break;
            }
        }

        return;

        AudioClip GetAudioClipFromCustomRoleType() =>
            PlayerControl.LocalPlayer.GetCustomRoleTypes() switch
            {
                CustomRoleTypes.Impostor => GetIntroSound(RoleTypes.Impostor),
                CustomRoleTypes.Crewmate => GetIntroSound(RoleTypes.Crewmate),
                CustomRoleTypes.Neutral => GetIntroSound(RoleTypes.Shapeshifter),
                CustomRoleTypes.Coven => GetIntroSound(RoleTypes.Phantom),
                _ => GetIntroSound(RoleTypes.Crewmate)
            };
    }

    private static AudioClip GetIntroSound(RoleTypes roleType)
    {
        return RoleManager.Instance.AllRoles.Find((Il2CppSystem.Predicate<RoleBehaviour>)(role => role.Role == roleType))?.IntroSound;
    }
}

[HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.BeginImpostor))]
internal static class BeginImpostorPatch
{
    public static bool Prefix(IntroCutscene __instance, ref List<PlayerControl> yourTeam)
    {
        CustomRoles role = PlayerControl.LocalPlayer.GetCustomRole();

        if (PlayerControl.LocalPlayer.IsImpostor() && role != CustomRoles.DoubleAgent && CustomRoleSelector.RoleResult.ContainsValue(CustomRoles.DoubleAgent))
        {
            foreach (var pc in Main.EnumeratePlayerControls())
            {
                if (pc.Is(CustomRoles.DoubleAgent) && !pc.AmOwner)
                    yourTeam.Add(pc);
            }
        }

        // Braid はコンビネーション相方の Driver とも互いに正体を認識しない (☆マークの専用オプションのみが唯一の可視化手段) ので、
        // ここの汎用「インポスターは味方 Madmate を知っている」チームリストからは除外する。
        if (PlayerControl.LocalPlayer.IsImpostor() && Options.ImpKnowWhosMadmate.GetBool())
        {
            foreach (var pc in Main.CachedAllPlayerControls())
            {
                if (pc.IsMadmate() && !pc.Is(CustomRoles.Braid) && !pc.AmOwner)
                    yourTeam.Add(pc);
            }
        }

        if (PlayerControl.LocalPlayer.IsMadmate())
        {
            yourTeam = new();
            yourTeam.Add(PlayerControl.LocalPlayer);

            if (Options.MadmateKnowWhosImp.GetBool() && !PlayerControl.LocalPlayer.Is(CustomRoles.Braid))
            {
                foreach (var pc in Main.CachedAllPlayerControls())
                {
                    if (pc.IsImpostor() && !pc.AmOwner)
                        yourTeam.Add(pc);
                }
            }

            if (Options.MadmateKnowWhosMadmate.GetBool())
            {
                foreach (var pc in Main.CachedAllPlayerControls())
                {
                    if (pc.IsMadmate() && !pc.AmOwner)
                        yourTeam.Add(pc);
                }
            }

            __instance.BackgroundBar.material.color = Palette.ImpostorRed;
            return true;
        }

        if (PlayerControl.LocalPlayer.IsCrewmate() && role.IsDesyncRole())
        {
            yourTeam = new();
            yourTeam.Add(PlayerControl.LocalPlayer);
            
            foreach (PlayerControl pc in Main.EnumeratePlayerControls().Where(x => !x.AmOwner))
                yourTeam.Add(pc);
            
            __instance.BeginCrewmate(yourTeam);
            __instance.BackgroundBar.material.color = Palette.CrewmateBlue;
            return false;
        }

        if (role.IsNeutral() || PlayerControl.LocalPlayer.Is(CustomRoles.Bloodlust))
        {
            yourTeam = new();
            yourTeam.Add(PlayerControl.LocalPlayer);
            foreach (PlayerControl pc in Main.EnumeratePlayerControls().Where(x => !x.AmOwner)) yourTeam.Add(pc);

            __instance.BeginCrewmate(yourTeam);
            __instance.BackgroundBar.material.color = new Color32(255, 171, 27, byte.MaxValue);
            return false;
        }

        BeginCrewmatePatch.Prefix(__instance, ref yourTeam);
        return true;
    }

    public static void Postfix(IntroCutscene __instance, ref List<PlayerControl> yourTeam)
    {
        BeginCrewmatePatch.Postfix(__instance, ref yourTeam);
    }
}

[HarmonyPatch(typeof(HudManager), nameof(HudManager.OnGameStart))]
internal static class IntroCutsceneDestroyPatch
{
    public static bool PreventKill;
    public static long IntroDestroyTS;

    /// <summary>試合の始まりのキルクール。「初手のキルクールダウンをリセットする」が ON なら役職の値、OFF なら「開始時のキルクールダウン」</summary>
    public static float FirstKillCooldown(PlayerControl pc)
    {
        if (Options.CurrentGameMode != CustomGameMode.Standard) return 10f;
        return Options.FixFirstKillCooldown.GetBool() && Main.AllPlayerKillCooldown.TryGetValue(pc.PlayerId, out float kcd) ? kcd : Options.StartingKillCooldown.GetFloat();
    }
    
    public static void Postfix( /*IntroCutscene __instance*/)
    {
        if (!GameStates.IsInGame) return;

        // 役職配り〜イントロで出たゴミが片付いた所で、暗転明けの見えない瞬間に圧縮つき GC を回す
        // (読み込み画面の GC はこのゴミより前なので、試合中の CoreCLR の確保が広がったまま残る)
        GcPrepass.Collect("introend");

        IntroDestroyTS = Utils.TimeStamp;
        AirshipSpawnHold.Begin();

        Main.IntroDestroyed = true;
        PreventKill = true;
        LateTask.New(() => PreventKill = false, Options.StartingKillCooldown?.GetFloat() ?? 10f, "PreventKillReset");

        BGMManager.SetTaskBGM();

        var apc = Main.AllPlayerControlsToList;

        // Set roleAssigned as false for overriding roles for modded players
        // for vanilla clients we use "Data.Disconnected"
        apc.Do(x => x.roleAssigned = false);

        if (AmongUsClient.Instance.AmHost)
        {
            EndKnot.Modules.OutfitShuffle.OnIntroFinished();

            LateTask.New(() =>
            {
                if (!GameStates.InGame || GameStates.IsEnded) return;

                apc.DoIf(x => x && ((x.AmOwner && Main.GM.Value) || ChatCommands.Spectators.Contains(x.PlayerId)), x => x.RpcSetCustomRole(CustomRoles.GM));
            }, 8f);
            
            var aapc = Main.AllAlivePlayerControlsToList;

            Utils.NumSnapToCallsThisRound = aapc.Count;
            
            // エアシップは湧き場所を選んだ順に始まる。まだ選んでいない人は RandomSpawn.AirshipSpawn が始める
            System.Collections.Generic.List<PlayerControl> spawned = Main.NormalOptions.MapId != 4
                ? aapc
                : aapc.Where(x => x.AmOwner || RandomSpawn.CustomNetworkTransformHandleRpcPatch.HasSpawned.Contains(x.PlayerId)).ToList();

            if (spawned.Count > 0)
            {
                if (Options.CurrentGameMode == CustomGameMode.Standard)
                {
                    if (Options.FixFirstKillCooldown.GetBool())
                    {
                        LateTask.New(() =>
                        {
                            spawned.Do(x =>
                            {
                                x.ResetKillCooldown(false);

                                if (Main.AllPlayerKillCooldown.TryGetValue(x.PlayerId, out float kcd))
                                    x.SetKillCooldown(kcd);
                            });
                        }, 2f, "FixKillCooldownTask");
                    }
                    else
                    {
                        int kcd = Options.StartingKillCooldown.GetInt();
                        LateTask.New(() => spawned.Do(x => x.SetKillCooldown(kcd)), 2f, "FixKillCooldownTask");
                    }
                }
            }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.SoloPVP when SoloPVP.SoloPVP_ChatDuringGame.GetBool():
                case CustomGameMode.FFA when FreeForAll.FFAChatDuringGame.GetBool():
                case CustomGameMode.Mingle when Mingle.ChatDuringGameOption.GetBool():
                case CustomGameMode.Quiz when Quiz.Chat:
                case CustomGameMode.HideAndSeek when CustomHnS.Chat:
                case CustomGameMode.NaturalDisasters when NaturalDisasters.Chat:
                case CustomGameMode.Standard when Options.ChatDuringGame.GetBool():
                    LateTask.New(Utils.SetChatVisibleForAll, 4f);
                    break;
            }

            // LateTask.New(() => Main.EnumeratePlayerControls().Do(pc ⇒ pc.RpcSetRoleDesync(RoleTypes.Shapeshifter, -3)), 2f, "SetImpostorForServer");

            PlayerControl lp = PlayerControl.LocalPlayer;

            // 【診断ロールバック 2026-07-17 19:55】+6秒遅延化 (17:41 デプロイ) の後から
            // 「入場失敗型」暗転が出現したため、発生側変更を 17:41 以前の形 (+0.1秒) へ全て戻して 1-bit 分離する。
            // 戻したもの: RpcChangeRoleBasis / SetActualSelfRolesAfterOverride / DoubleAgent の +6s 遅延、
            // ゲーム開始 +8s の予防 ReactorFlash、会議安全窓の +9.5s フロア。
            //
            // 【T2退避 2026-07-29】この三点セットは vanilla SetRole (canOverride=true) で、+0.1s 発火では
            // まだ intro 中のクライアント (GM ホスト intro 7-9s < 客 10-11s+) に毎ゲーム着弾する (暗転容疑 🔴#1)。
            // FirstTurnMeeting ON のときは初手会議トリガーの直前 (= entry gate で全客 confirm 済み・
            // 会議送信より前) まで退避する。会議中への遅延は厳禁 — vanilla クライアントは MeetingHud 表示中に
            // SetRole を受けると会議 UI 状態が壊れる (07-17 の +6s 版が重症入場失敗型を生んだ機序)。
            // AntiBlackout のジャグリング (SetOptimalRoleTypes) は会議クローズ時 (MeetingHud.OnDestroy) 発火なので、
            // 追放画面〜SkipTasks 窓への着弾も watchdog 側の条件で回避する。
            // TOHK の「初手会議があるなら役職復元の最終波を送らない」設計 (StandardIntro.cs:308) と同型。
            // Rollback bit: EndKnot_DATA/disable_t2_meeting_deferral.txt → 従来 +0.1s 固定。
            T2RoleClusterFired = false;
            NameBroadcastHold = false;
            bool deferT2Cluster;

            try
            {
                deferT2Cluster = Options.CurrentGameMode == CustomGameMode.Standard &&
                                 Options.FirstTurnMeeting.GetBool() &&
                                 !System.IO.File.Exists($"{Main.DataPath}/EndKnot_DATA/disable_t2_meeting_deferral.txt");
            }
            catch { deferT2Cluster = false; }

            // 【T2残党退避 2026-07-31】毎フレ SetName broadcast の保留を初手会議明けまで延長する
            // (解除は Utils.AfterMeetingTasks / watchdog 発火時)。intro 中の保留自体は無条件
            // (PlayerControlPatch 側の !Main.IntroDestroyed 判定)。
            NameBroadcastHold = deferT2Cluster;

            if (deferT2Cluster)
            {
                // 通常経路は FirstTurnMeetingTrigger 側で発火。保険: 15s 経っても未発火なら、
                // 会議/ジャグリング窓 (SkipTasks) の外に出て 2 秒静定してから単独発火する
                // (SkipTasks=false と同フレームで走る AfterMeetingTasks バースト = 既知 kick 形状 との合流回避)。
                System.Collections.IEnumerator T2ClusterWatchdog()
                {
                    yield return new WaitForSecondsRealtime(15f);

                    while (!T2RoleClusterFired)
                    {
                        if (!GameStates.IsInGame || AmongUsClient.Instance.IsGameOver || GameStates.IsLobby) yield break;

                        if (!GameStates.IsMeeting && !AntiBlackout.SkipTasks)
                        {
                            yield return new WaitForSecondsRealtime(2f);
                            if (!GameStates.IsInGame || AmongUsClient.Instance.IsGameOver || GameStates.IsLobby) yield break;

                            if (!GameStates.IsMeeting && !AntiBlackout.SkipTasks)
                            {
                                FireT2RoleCluster("watchdog +15s");
                                yield break;
                            }
                        }

                        yield return null;
                    }
                }

                Main.Instance.StartCoroutine(T2ClusterWatchdog());
            }
            else
                LateTask.New(() => FireT2RoleCluster("immediate +0.1s"), 0.1f, log: false);

            if (Options.UsePets.GetBool() && Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.HideAndSeek or CustomGameMode.CaptureTheFlag or CustomGameMode.BedWars or CustomGameMode.Snowdown)
            {
                // Pet 配布/表示の RPC は名前更新バーストと同フレームに集中させず、後ろにずらして 1 人ずつ分散送信する
                System.Collections.IEnumerator GrantPetForEveryone()
                {
                    foreach (PlayerControl pc in aapc)
                    {
                        if (!GameStates.IsInGame) yield break;
                        if (pc == null || pc.Data == null || pc.Is(CustomRoles.GM)) continue;

                        string petId = PetsHelper.GetPetId();
                        PetsHelper.SetPet(pc, petId);
                        Logger.Info($"{pc.GetNameWithRole()} => {GetString(petId)} Pet", "PetAssign");

                        yield return null;
                    }
                }

                System.Collections.IEnumerator ShowPetForEveryone()
                {
                    lp.Notify(GetString("GLHF"), 2f);

                    // 公式鯖では SetPet が正規 serialize (SyncOutfitData) で shapeshift リフレッシュ込みのため、表示用 spoof shapeshift は不要・有害
                    if (GameStates.CurrentServerType == GameStates.ServerType.Vanilla) yield break;

                    foreach (PlayerControl pc in aapc)
                    {
                        if (!GameStates.IsInGame) yield break;
                        if (pc == null || pc.Data == null || pc.IsHost()) continue;

                        try
                        {
                            var sender = CustomRpcSender.Create("Shapeshift After Pet Assign On Game Start", SendOption.Reliable);

                            if (AmongUsClient.Instance.AmClient)
                                pc.Shapeshift(pc, false);

                            sender.AutoStartRpc(pc.NetId, 46);
                            sender.WriteNetObject(pc);
                            sender.Write(false);
                            sender.EndRpc();

                            sender.Notify(pc, GetString("GLHF"), out sender, 2f);

                            sender.SendMessage();
                        }
                        catch (Exception ex) { Logger.Fatal(ex.ToString(), "IntroPatch.RpcShapeshift"); }

                        yield return null;
                    }
                }

                Main.ProcessShapeshifts = false;

                LateTask.New(() => Main.Instance.StartCoroutine(GrantPetForEveryone()), 4.5f, "Grant Pet For Everyone");
                LateTask.New(() => Main.Instance.StartCoroutine(ShowPetForEveryone()), 6f, "Show Pet For Everyone");

                LateTask.New(() => Main.ProcessShapeshifts = true, 2f, "Enable SS Processing");
            }

            try
            {
                System.Collections.Generic.List<PlayerControl> spectators = ChatCommands.Spectators.ToList().ToValidPlayers();
                if (Main.GM.Value) spectators.Add(PlayerControl.LocalPlayer);

                // Exiled broadcast は T2 アンカーへ退避せず即時発火する。退避すると、その窓の間
                // vanilla-alive として露出し続けたうえ、組織的早期会議 (通報/緊急はゲート対象外) で
                // 保留分が凍結して、GM/観戦者が投票名簿に載る抜け道になってしまう。
                spectators.ForEach(x =>
                {
                    x.RpcExileV2();
                    Main.PlayerStates[x.PlayerId].SetDead();
                });

                // T2Probe: この Exiled broadcast はクライアント intro 中に着弾する (暗転容疑 🔴#2 の計器)
                if (spectators.Count > 0) Logger.Info($"T2 anchor: spectator/GM ghosting Exiled broadcast x{spectators.Count}", "T2Probe");
            }
            catch (Exception e) { Utils.ThrowException(e); }

            if (Options.RandomSpawn.GetBool() && Main.CurrentMap != MapNames.Airship && AmongUsClient.Instance.AmHost && Options.CurrentGameMode is not CustomGameMode.CaptureTheFlag and not CustomGameMode.KingOfTheZones and not CustomGameMode.BedWars and not CustomGameMode.Deathrace)
            {
                // 【T2残党退避 2026-07-31】FTM 退避時はこの一斉 SnapTo を出さない — 初手会議明けの
                // ExilePatch.WrapUp (RandomSpawn 再散布) が同じ仕事をするため、intro 窓では純粋な無駄弾。
                if (deferT2Cluster)
                    Logger.Info($"T2 anchor: RandomSpawn SnapTo burst skipped (FTM deferral; ExilePatch re-scatter covers) x{aapc.Count}", "T2Probe");
                else
                {
                    var map = RandomSpawn.SpawnMap.GetSpawnMap();
                    aapc.Do(map.RandomTeleport);
                    Logger.Info($"T2 anchor: RandomSpawn SnapTo burst x{aapc.Count}", "T2Probe");
                }
            }

            try
            {
                if (lp.HasDesyncRole())
                {
                    lp.Data.Role.AffectedByLightAffectors = false;

                    foreach (PlayerControl target in apc)
                    {
                        try
                        {
                            // Set all players as killable players
                            target.Data.Role.CanBeKilled = true;

                            // When target is impostor, set name color as white
                            target.cosmetics.SetNameColor(Color.white);
                            target.Data.Role.NameColor = Color.white;
                        }
                        catch (Exception e) { Utils.ThrowException(e); }
                    }
                }
            }
            catch (Exception e) { Utils.ThrowException(e); }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.Standard:
                    Blessed.AfterMeetingTasks();
                    break;
                case CustomGameMode.KingOfTheZones:
                    Main.Instance.StartCoroutine(KingOfTheZones.GameStart());
                    break;
                case CustomGameMode.HotPotato:
                    HotPotato.OnGameStart();
                    break;
                case CustomGameMode.Quiz:
                    Main.Instance.StartCoroutine(Quiz.OnGameStart());
                    break;
                case CustomGameMode.StopAndGo:
                    StopAndGo.OnGameStart();
                    break;
                case CustomGameMode.TheMindGame:
                    Main.Instance.StartCoroutine(TheMindGame.OnGameStart());
                    break;
                case CustomGameMode.CaptureTheFlag:
                    Main.Instance.StartCoroutine(CaptureTheFlag.OnGameStart());
                    break;
                case CustomGameMode.RoomRush:
                    Main.Instance.StartCoroutine(RoomRush.GameStartTasks());
                    break;
                case CustomGameMode.BedWars:
                    Main.Instance.StartCoroutine(BedWars.OnGameStart());
                    break;
                case CustomGameMode.Deathrace:
                    Main.Instance.StartCoroutine(Deathrace.GameStart());
                    break;
                case CustomGameMode.Mingle:
                    Main.Instance.StartCoroutine(Mingle.GameStart());
                    break;
                case CustomGameMode.Snowdown:
                    Snowdown.GameStart();
                    break;
            }

            if (AFKDetector.ActivateOnStart.GetBool()) LateTask.New(() => aapc.Do(AFKDetector.RecordPosition), 1f, log: false);

            LateTask.New(() => Main.Instance.StartCoroutine(Utils.NotifyEveryoneAsync()), 6f, "NotifyEveryoneAsync On Game Start");
            LateTask.New(Utils.MarkEveryoneDirtySettings, 0.5f, "SyncAllSettings On Game Start");
            LateTask.New(() => Main.Instance.StartCoroutine(ShipStatusFixedUpdatePatch.Postfix()), 5f, "ShipStatusFixedUpdatePatch Postfix Start");

            // 【TOHK 統一 2026-07-17】暗転対策のフォーク独自タイミング機構 (会議安全窓/+8s予防フラッシュ/
            // +6s遅延) は全撤去し、TOHK 実戦形 (毎会議後 AftermeetingFlash + /kf + intro終了+1秒の初手会議)
            // に統一した。
            // 【2026-07-28】固定 +1s は GM ホストの短縮 intro と遅いクライアントのレースを残す
            // ため、クライアント入場完了確認方式 (ClientEntryProbe) に置換。
            // 全リモートクライアントの NetTransform seq 前進 (= intro 明けの証拠) を待ってから発火する。
            // 最短 +1s (従来互換)・最大 +13s (2026-08-04: 8s→13s 延長・cap 到達時の未confirm 客は
            // 会議明けに FixBlackScreen 救済へ回す)。Rollback bit: EndKnot_DATA/disable_entry_gate.txt
            if (Options.CurrentGameMode == CustomGameMode.Standard && Options.FirstTurnMeeting.GetBool())
                ClientEntryProbe.StartGate(FirstTurnMeetingTrigger);

            Utils.CheckAndSetVentInteractions();
        }
        else
        {
            foreach (PlayerControl player in apc)
            {
                Main.PlayerStates.TryAdd(player.PlayerId, new(player.PlayerId));
                Main.PlayerStates[player.PlayerId].InitTask(player);
            }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.Snowdown:
                    Snowdown.GameStart();
                    break;
                case CustomGameMode.StopAndGo:
                    StopAndGo.RoundTimer = Stopwatch.StartNew();
                    break;
            }
        }

        Logger.Info("OnDestroy", "IntroCutscene");
        
        GameStates.InGame = true;

        LateTask.New(() =>
        {
            Main.GameTimer.Restart();
            
            if (AmongUsClient.Instance.AmHost && SubmergedCompatibility.IsSubmerged())
                Main.EnumerateAlivePlayerControls().DoIf(x => !x.IsInRoom((SystemTypes)SubmergedCompatibility.SubmergedSystemTypes.LowerCentral) && !x.IsInRoom((SystemTypes)SubmergedCompatibility.SubmergedSystemTypes.UpperCentral), x => x.TP(new Vector2(3.32f, -26.57f)));
            
            if (!HudManager.InstanceExists) return;

            HudManager hud = HudManager.Instance;

            HudSpritePatch.DefaultIcons =
            [
                hud.KillButton.graphic.sprite,
                hud.AbilityButton.graphic.sprite,
                hud.ImpostorVentButton.graphic.sprite,
                hud.SabotageButton.graphic.sprite,
                hud.PetButton.graphic.sprite,
                hud.ReportButton.graphic.sprite,
                hud.SecondaryAbilityButton.graphic.sprite
            ];
            
            hud.SetRolePanelOpen(true);
            
            if (Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.HideAndSeek && !Utils.HasTasks(PlayerControl.LocalPlayer.Data, forRecompute: false))
                hud.TaskPanel.open = false;
            
            if (!AmongUsClient.Instance.AmHost || !Lovers.PrivateChat.GetBool() || Options.ChatDuringGame.GetBool()) return;

            // 初手強制会議 (FirstTurnMeetingTrigger) が intro 終了+1〜8秒 (ClientEntryProbe ゲート) で走るため、
            // ここでの解禁は見送り、その会議が終わったあとの Utils.AfterMeetingTasks 側の解禁に任せる。
            if (Options.CurrentGameMode == CustomGameMode.Standard && Options.FirstTurnMeeting.GetBool()) return;

            Main.LoversPlayers.ForEach(x => x.SetChatVisible(true));
            Lovers.SendSharedChatNotice();
        }, 1f, log: false);

        LateTask.New(() =>
        {
            if (Main.CurrentMap == MapNames.Airship && FastVector2.DistanceWithinRange(PlayerControl.LocalPlayer.Pos(), new Vector2(-25f, 40f), 8f) && PlayerControl.LocalPlayer.Is(CustomRoles.GM))
                PlayerControl.LocalPlayer.NetTransform.SnapTo(new(15.5f, 0.0f), (ushort)(PlayerControl.LocalPlayer.NetTransform.lastSequenceId + 8));
        }, 4f, "Airship Spawn FailSafe");
    }

    // FirstTurnMeeting: TOHK 同等の intro 終了+1秒 (TOHK は IntroCutscene.OnDestroy + 0.7f + LagTime ≒ 1秒)。
    private static void FirstTurnMeetingTrigger()
    {
        if (!GameStates.IsInGame || MeetingHud.Instance || ExileController.Instance) return;

        // 【T2退避 2026-07-29 → 恒久修正 2026-08-11】三点セットは会議送信より前に
        // 発火させる (会議中の vanilla クライアントに SetRole を撃つと MeetingHud 状態が壊れる — 07-17
        // +6s 版の事故機序)。当初は FIFO の受信順 (役職→会議) だけで足りると考えていたが、順序が
        // 保たれても SetRole 処理の直後フレームに MeetingHud が来ると vanilla 客は壊れる (キル持ち
        // クルー役職=crew desync Impostor の実基底再送を受けたバニラ客が初手から暗転・EKR 役職で 3/3
        // 再現、+0.1s 発火の 1-bit 分離で機序確定)。entry gate 完了 = 全客 intro 明け確認済みの時点で
        // クラスタを発火し、会議送信は実時間で 2.5 秒離して客の SetRole 処理を静定させる。
        FireT2RoleCluster("entry-gate (pre-first-meeting)");

        LateTask.New(() =>
        {
            if (!GameStates.IsInGame || MeetingHud.Instance || ExileController.Instance) return;

            PlayerControl host = PlayerControl.LocalPlayer;
            if (!host || !host.IsAlive()) host = Main.AllAlivePlayerControlsToList.FirstOrDefault();
            if (host) host.NoCheckStartMeeting(null, force: true);
        }, 2.5f, "FirstTurnMeeting after T2 settle", log: false);
    }

    private static bool T2RoleClusterFired;

    // 毎フレ SetName broadcast (PlayerControlPatch) を初手会議明けまで保留するフラグ。
    // 解除: Utils.AfterMeetingTasks (どの会議明けでも) / watchdog・immediate モードの FireT2RoleCluster / 次ゲームの Postfix。
    public static bool NameBroadcastHold { get; internal set; }

    // ホスト intro 明けの SetRole 三点セット (RpcChangeRoleBasis / SetActualSelfRolesAfterOverride / DoubleAgent)。
    // 全て vanilla SetRole (canOverride=true) を書き、intro 構築中の vanilla クライアントに当てると
    // RoleBehaviour 再構築でイントロコルーチンを壊す暗転容疑がある。発火タイミングは Postfix 側の
    // T2退避ディスパッチ (immediate +0.1s / pre-first-meeting / watchdog) が決める。
    private static void FireT2RoleCluster(string mode)
    {
        if (T2RoleClusterFired || !GameStates.IsInGame || !AmongUsClient.Instance.AmHost) return;

        T2RoleClusterFired = true;

        // 会議アンカーが来なかった (watchdog / immediate) 場合は SetName 保留をここで解く —
        // 会議明けの NotifyRoles 張り直しが無いまま丸ラウンド保留するのを防ぐ。
        if (mode != "pre-first-meeting") NameBroadcastHold = false;

        PlayerControl lp = PlayerControl.LocalPlayer;
        var aapc = Main.AllAlivePlayerControlsToList;

        lp.RpcChangeRoleBasis(lp.GetCustomRole());

        // 上の ChangeRoleBasis はホストの役職を全クライアントへ書き直すため、
        // イントロ中に張った一匹狼の per-client 偽装が消える。張り直す。
        OneWolf.ApplyDesync();

        LateTask.New(() =>
        {
            lp.SetKillCooldown(10f);

            foreach (PlayerControl pc in aapc)
            {
                if (!pc) continue;

                pc.RpcResetAbilityCooldown();

                if (pc.GetCustomRole().UsesPetInsteadOfKill())
                    pc.AddAbilityCD(10);
                else
                    pc.AddAbilityCD(false);

                // 開始直後のキル禁止の窓 (PreventKill) の間は PetActionsPatch.OnPetUse がペット押下を無音で捨てるので、
                // 表示上のクールダウンが窓より先に明けると「押せるのに何も起きない」になる。窓の残りまで延ばす
                if (IntroCutsceneDestroyPatch.PreventKill && Main.AbilityCD.TryGetValue(pc.PlayerId, out var abilityCD))
                {
                    long now = Utils.TimeStamp;
                    var windowLeft = (int)Math.Ceiling((Options.StartingKillCooldown?.GetFloat() ?? 10f) - (now - IntroCutsceneDestroyPatch.IntroDestroyTS));
                    if (abilityCD.TotalCooldown - (now - abilityCD.StartTimeStamp) < windowLeft) pc.AddAbilityCD(windowLeft);
                }
            }
        }, 0.8f, log: false);

        StartGameHostPatch.RpcSetRoleReplacer.SetActualSelfRolesAfterOverride();

        var doubleAgents = aapc.Where(x => x.Is(CustomRoles.DoubleAgent)).ToList();

        if (doubleAgents.Count > 0)
        {
            aapc.DoIf(x => x.Is(Team.Impostor), x =>
            {
                var sender = CustomRpcSender.Create("Double Agent", SendOption.Reliable);
                doubleAgents.ForEach(da => sender.RpcSetRole(da, RoleTypes.Impostor, x.OwnerId, changeRoleMap: true));
                sender.SendMessage();
            });
        }

        Logger.Info($"T2 role cluster fired ({mode}): ChangeRoleBasis(host={lp.GetCustomRole()}), doubleAgents={doubleAgents.Count}", "T2Probe");
    }
}