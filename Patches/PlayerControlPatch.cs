using System;
using System.Collections.Generic;
using System.Linq;
using AmongUs.GameOptions;
using EndKnot.Gamemodes;
using EndKnot.Modules;
using EndKnot.Modules.Ekm;
using EndKnot.Patches;
using EndKnot.Roles;
using HarmonyLib;
using Hazel;
using InnerNet;
using UnityEngine;
using static EndKnot.Translator;
using static EndKnot.Utils;
using Tree = EndKnot.Roles.Tree;

namespace EndKnot;

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CheckProtect))]
internal static class CheckProtectPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target)
    {
        if (!AmongUsClient.Instance.AmHost || AntiBlackout.SkipTasks || target.Data.IsDead || !target.IsAlive()) return false;

        Logger.Info($"CheckProtect: {__instance.GetNameWithRole().RemoveHtmlTags()} => {target.GetNameWithRole().RemoveHtmlTags()}", "CheckProtect");

        if (__instance.HasAbilityCD())
        {
            if (!__instance.AmOwner) __instance.Notify(GetString("AbilityOnCooldown"));
            else Main.Instance.StartCoroutine(ExternalRpcPetPatch.FlashCooldownTimer());

            // On cooldown: skip vanilla CheckProtect (return false) so it does NOT broadcast a ProtectPlayer
            // shield animation. Returning true played the green GA shield even though the ghost-role OnProtect
            // dispatch below never runs while on cooldown — misleading players (esp. shield roles like
            // AsistingAngel/GA/Shade) into thinking a protect/shield was applied when nothing happened.
            return false;
        }

        if (__instance.Is(CustomRoles.EvilSpirit))
        {
            if (target.Is(CustomRoles.Spiritcaller))
                Spiritcaller.ProtectSpiritcaller();
            else
                Spiritcaller.HauntPlayer(target);

            __instance.AddAbilityCD(Spiritcaller.SpiritAbilityCooldown.GetInt());
            return true;
        }

        if (GhostRolesManager.AssignedGhostRoles.TryGetValue(__instance.PlayerId, out (CustomRoles Role, IGhostRole Instance) ghostRole))
        {
            __instance.AddAbilityCD(ghostRole.Instance.Cooldown);

            if (!ghostRole.Instance.OnProtect(__instance, target))
            {
                // OnProtect was an internal-validation no-op (charges exhausted / invalid target / jammed /
                // already-protected): undo the speculatively pre-loaded cooldown above and skip the
                // vanilla shield broadcast, so a no-op press doesn't burn a full CD or fake a protect.
                __instance.RemoveAbilityCD();
                return false;
            }

            // Forewarner only sends cards to the target: keep the cooldown, but give no shield.
            if (ghostRole.Role == CustomRoles.Forewarner) return false;

            return true;
        }

        if (__instance.Is(CustomRoles.Sheriff))
        {
            if (__instance.Data.IsDead)
            {
                Logger.Info("Blocked", "CheckProtect");
                return false;
            }
        }

        return true;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcMurderPlayer))] // never used by the mod (except lobby kill)
internal static class RpcMurderPlayerPatch
{
    public static bool Prefix()
    {
        return GameStates.IsLobby;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CmdCheckMurder))] // Modded
internal static class CmdCheckMurderPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target)
    {
        if (AmongUsClient.Instance.AmHost)
            __instance.CheckMurder(target);
        else
        {
            MessageWriter messageWriter = AmongUsClient.Instance.StartRpcImmediately(__instance.NetId, (byte)RpcCalls.CheckMurder, SendOption.Reliable);
            messageWriter.WriteNetObject(target);
            AmongUsClient.Instance.FinishRpcImmediately(messageWriter);
        }

        return false;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CheckMurder))] // Vanilla
internal static class CheckMurderPatch
{
    public static readonly Dictionary<byte, float> TimeSinceLastKill = [];

    public static void Update(byte id)
    {
        if (TimeSinceLastKill.ContainsKey(id))
        {
            TimeSinceLastKill[id] += Time.deltaTime;
            if (15f < TimeSinceLastKill[id]) TimeSinceLastKill.Remove(id);
        }
    }

    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target)
    {
        try
        {
            if (!AmongUsClient.Instance.AmHost) return false;

            if (GameStates.IsLobby)
            {
                if (target != null && Options.LobbyKillEnabled?.GetBool() == true) LobbyKillSystem.ProcessLobbyKill(__instance, target.PlayerId);
                return false;
            }

            PlayerControl killer = __instance;

            if (Thanos.Snapping) return false;

            // CNO (PlayerId >= 200) は host の AllPlayerControls からは外してあるが、非モッド客のローカルには
            // 残るため client のキルボタンの対象になりうる。Main.PlayerStates に登録が無いので以降の参照が
            // KeyNotFoundException になる — キルごと無効化する
            if (target.PlayerId >= 200)
            {
                // ジェミニの分身だけは「キルを吸収して消える」(それ以外の CNO は従来どおり完全に無反応)
                Gemini.TryAbsorbKill(killer, target);
                // IKillableDummy を名乗る CNO (ダミー類) はここでキルを受け取る。客のローカルには CNO が
                // 残っているのでキルボタンが光る = 客はこの経路で普通に殺せる。ホストは AllPlayerControls
                // から CNO を外している都合でボタンが光らないため、別途ペット押下の近接判定を用意してある
                // (PetActionsPatch.OnPetUse)。
                CustomNetObject.TryKillDummy(killer, target);
                return false;
            }

            AFKDetector.SetNotAFK(killer.PlayerId);

            Logger.Info($"{killer.GetNameWithRole().RemoveHtmlTags()} => {target.GetNameWithRole().RemoveHtmlTags()}", "CheckMurder");

            if (killer.Data.IsDead)
            {
                Logger.Info($"Killer {killer.GetNameWithRole().RemoveHtmlTags()} is dead, kill canceled", "CheckMurder");
                return false;
            }

            if (AntiBlackout.SkipTasks)
            {
                Logger.Info("CheckMurder while AntiBlackOut protection is in progress, kill canceled", "CheckMurder");
                return false;
            }

            if (!Main.IntroDestroyed)
            {
                Logger.Info("CheckMurder while intro is not destroyed, kill canceled", "CheckMurder");
                return false;
            }

            if (SeekerBody.InWindow)
            {
                Logger.Info("CheckMurder while the GameManager is being swapped, kill canceled", "CheckMurder");
                return false;
            }

            if (killer.Is(CustomRoles.Dizzy))
            {
                Vector2 pos = killer.Pos();
                float range = killer.GetKillDistance();
                PlayerControl[] allInRange = FastVector2.GetPlayersInRange(pos, range, x => x.PlayerId != killer.PlayerId).ToArray();

                if (allInRange.Length > 1)
                {
                    PlayerControl tempTarget = target;
                    target = allInRange.RandomElement();
                    Logger.Info($"Target was {tempTarget.GetNameWithRole()}, new target is {target.GetNameWithRole()}", "Dizzy");
                }
            }

            if (target.Is(CustomRoles.Detour) && target.GetAbilityUseLimit() >= 1f)
            {
                target.RpcRemoveAbilityUse();
                PlayerControl tempTarget = target;
                FastVector2.TryGetClosestPlayerTo(tempTarget, out target, x => x.PlayerId != killer.PlayerId);
                Logger.Info($"Target was {tempTarget.GetNameWithRole()}, new target is {target.GetNameWithRole()}", "Detour");

                if (tempTarget.AmOwner)
                {
                    Detour.TotalRedirections++;
                    if (Detour.TotalRedirections >= 3) Achievements.Type.CantTouchThis.CompleteAfterGameEnd();
                }
            }

            if (Spirit.TryGetSwapTarget(target, out PlayerControl newTarget))
            {
                Logger.Info($"Target was {target.GetNameWithRole()}, new target is {newTarget.GetNameWithRole()}", "Spirit");
                target = newTarget;
            }

            if (!target.Data
                || target.inVent
                || target.inMovingPlat
                || target.MyPhysics.Animations.IsPlayingEnterVentAnimation()
                || target.MyPhysics.Animations.IsPlayingAnyLadderAnimation()
                || target.onLadder)
            {
                Logger.Info("The target is in a state where they cannot be killed, kill canceled.", "CheckMurder");
                return false;
            }

            if (target.Data.IsDead)
            {
                Logger.Info("Target is already dead, kill canceled", "CheckMurder");
                return false;
            }

            if (MeetingHud.Instance)
            {
                Logger.Info("Kill during meeting, canceled", "CheckMurder");
                return false;
            }

            if (KillCooldownStarter.IsWaiting(killer.PlayerId))
            {
                Logger.Info("The kill cooldown is about to start, kill canceled", "CheckMurder");
                return false;
            }

            float minTime = CalculatePingDelay();

            // No value is stored in TimeSinceLastKill || Stored time is greater than or equal to minTime => Allow kill
            // ↓ If not allowed
            if (TimeSinceLastKill.TryGetValue(killer.PlayerId, out float time) && time < minTime)
            {
                Logger.Info($"Last kill was too shortly before, canceled - time: {time}, minTime: {minTime}", "CheckMurder");
                return false;
            }

            TimeSinceLastKill[killer.PlayerId] = 0f;

            if (!killer.Is(CustomRoles.Focused))
            {
                if (target.Is(CustomRoles.Diseased))
                {
                    if (!Main.KilledDiseased.TryAdd(killer.PlayerId, 1))
                        Main.KilledDiseased[killer.PlayerId] += 1;
                }

                if (target.Is(CustomRoles.Antidote))
                {
                    if (!Main.KilledAntidote.TryAdd(killer.PlayerId, 1))
                        Main.KilledAntidote[killer.PlayerId] += 1;
                }
            }

            killer.ResetKillCooldown(false);

            if (killer.PlayerId != target.PlayerId && !killer.CanUseKillButton())
            {
                Logger.Info(killer.GetNameWithRole().RemoveHtmlTags() + " cannot use their kill button, the kill was blocked", "CheckMurder");
                return false;
            }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.SoloPVP:
                    SoloPVP.OnPlayerAttack(killer, target);
                    return false;
                case CustomGameMode.FFA:
                    FreeForAll.OnPlayerAttack(killer, target);
                    return false;
                case CustomGameMode.HotPotato:
                    (byte holderID, byte lastHolderID) = HotPotato.GetState();
                    if (HotPotato.CanPassViaKillButton && holderID == killer.PlayerId && (lastHolderID != target.PlayerId || Main.AllAlivePlayerControls.Count <= 2))
                        HotPotato.FixedUpdatePatch.PassHotPotato(target, false);
                    return false;
                case CustomGameMode.Mingle:
                case CustomGameMode.TheMindGame:
                case CustomGameMode.StopAndGo:
                case CustomGameMode.RoomRush:
                case CustomGameMode.NaturalDisasters:
                case CustomGameMode.Speedrun when !Speedrun.OnCheckMurder(killer, target):
                    return false;
                case CustomGameMode.Quiz:
                    if (Quiz.AllowKills) killer.Kill(target);
                    return false;
                case CustomGameMode.Speedrun:
                    killer.Kill(target);
                    return false;
                case CustomGameMode.HideAndSeek:
                    CustomHnS.OnCheckMurder(killer, target);
                    return false;
                case CustomGameMode.CaptureTheFlag:
                    CaptureTheFlag.OnCheckMurder(killer, target);
                    return false;
                case CustomGameMode.KingOfTheZones:
                    KingOfTheZones.OnCheckMurder(killer, target);
                    return false;
                case CustomGameMode.BedWars:
                    BedWars.OnCheckMurder(killer, target);
                    return false;
                case CustomGameMode.Deathrace:
                    Deathrace.OnCheckMurder(killer, target);
                    return false;
                case CustomGameMode.Snowdown:
                    Snowdown.OnCheckMurder(killer, target);
                    return false;
            }
            
            PlagueBearer.CheckAndSpreadInfection(killer, target);
            PlagueBearer.CheckAndSpreadInfection(target, killer);

            Deadlined.SetDone(killer);

            if (ToiletMaster.OnAnyoneCheckMurderStart(killer, target)) return false;
            if (Dad.OnAnyoneCheckMurderStart(target)) return false;
            if (Quarry.OnAnyoneCheckMurderStart(killer, target)) return false;

            Simon.RemoveTarget(killer, Simon.Instruction.Kill);

            if (Mastermind.ManipulatedPlayers.ContainsKey(killer.PlayerId))
                return Mastermind.ForceKillForManipulatedPlayer(killer, target);

            if (target.Is(CustomRoles.Spy) && !Spy.OnKillAttempt(killer, target)) return false;
            if (!Starspawn.CheckInteraction(killer, target)) return false;

            if (Penguin.IsVictim(killer)) return false;

            Sniper.TryGetSniper(target.PlayerId, ref killer);
            if (killer != __instance) Logger.Info($"Real Killer: {killer.GetNameWithRole().RemoveHtmlTags()}", "CheckMurder");

            if (Pelican.IsEaten(target.PlayerId)) return false;

            if (killer.IsRoleBlocked())
            {
                killer.Notify(BlockedAction.Kill.GetBlockNotify());
                return false;
            }

            if (Pursuer.OnClientMurder(killer)) return false;

            if (Main.PlayerStates[target.PlayerId].Role is Veteran veteran && Veteran.VeteranAlertActivatesOnNonKillingInteractions.GetBool() && !veteran.OnCheckMurderAsTarget(killer, target))
                return false;

            Seamstress.OnAnyoneCheckMurder(killer, target);
            
            Empress.OnInteraction(target);

            if (killer.PlayerId != target.PlayerId)
            {
                switch (killer.Is(CustomRoles.Bloodlust))
                {
                    case false when !CheckMurder():
                        return false;
                    case true when killer.GetCustomRole().GetDYRole() is RoleTypes.Impostor or RoleTypes.Shapeshifter or RoleTypes.Phantom:
                        if (killer.CheckDoubleTrigger(target, () =>
                        {
                            if (CheckMurder()) killer.RpcCheckAndMurder(target);
                        }))
                            killer.RpcCheckAndMurder(target);

                        return false;
                }

                bool CheckMurder() => target.Is(CustomRoles.Fragile) || Ambusher.FragilePlayers.ContainsKey(target.PlayerId) || Main.PlayerStates[killer.PlayerId].Role.OnCheckMurder(killer, target);
            }

            // 通常キルも本番の判定を通す。打診 (check:true) は副作用を起こさないので、
            // ここを打診のままにすると回数型・確率型の守りも反撃・身代わりも一度も発火しない。
            // キルは下の Unlucky / Mare / Swift / Magnet を挟んでから撃つため、判定だけの入口を使う。
            if (!PassesGate(killer, target)) return false;

            if (killer.Is(CustomRoles.Doppelganger)) Doppelganger.OnCheckMurderEnd(killer, target);
            if (killer.Is(CustomRoles.Autoscopy)) Autoscopy.OnCheckMurderEnd(killer, target);

            if (killer.Is(CustomRoles.Unlucky))
            {
                if (IRandom.Instance.Next(0, 100) < Options.UnluckyKillSuicideChance.GetInt())
                {
                    killer.Suicide();
                    return false;
                }
            }

            if (killer.Is(CustomRoles.Mare)) killer.ResetKillCooldown();

            if (!DoubleTrigger.FirstTriggerTimer.ContainsKey(killer.PlayerId) && killer.Is(CustomRoles.Swift) && !target.Is(CustomRoles.Pestilence))
            {
                target.Suicide(PlayerState.DeathReason.Kill, killer);
                killer.SetKillCooldown();
                Main.PlayerStates[killer.PlayerId].Role.OnMurder(killer, target);
                Mimic.OnMurder(killer, target);
                Eclipsed.OnMurder(killer, target);
                RPC.PlaySoundRPC(killer.PlayerId, Sounds.KillSound);
                return false;
            }

            if (killer.Is(CustomRoles.Magnet) && !target.Is(CustomRoles.Pestilence))
            {
                Vector2 pulledFrom = target.Pos();

                if (target.TP(killer))
                {
                    ExplosionFx.Play(ExplosionFx.Kind.WarpOut, pulledFrom, 1f);
                    ExplosionFx.Play(ExplosionFx.Kind.WarpIn, killer.Pos(), 1f);
                }

                LateTask.New(() => killer.RpcCheckAndMurder(target), 0.1f, log: false);
                return false;
            }

            //==Kill processing==
            GhostNoiseSender.OnTargetMurdered(target);
            __instance.Kill(target);
            //===================
        }
        catch (Exception e) { ThrowException(e); }

        return false;
    }

    public static bool RpcCheckAndMurder(PlayerControl killer, PlayerControl target, bool check = false, AttackKind kind = AttackKind.Murder)
    {
        if (!AmongUsClient.Instance.AmHost) return false;

        if (!target) target = killer;

        if (!PassesGate(killer, target, check, kind)) return false;

        if (!check) GhostNoiseSender.OnTargetMurdered(target);
        if (!check) killer.Kill(target);

        if (killer.Is(CustomRoles.Doppelganger)) Doppelganger.OnCheckMurderEnd(killer, target);
        if (killer.Is(CustomRoles.Autoscopy)) Autoscopy.OnCheckMurderEnd(killer, target);

        return true;
    }

    /// <summary>
    ///     関所の判定だけを走らせ、最後のキルは呼び出し側に任せる。
    ///     <see cref="RpcCheckAndMurder" /> を通らない経路 (間接死・処刑系・反撃) を
    ///     梯子へ載せるための入口で、<c>AttackDefense.Pierces</c> を直接呼ぶ近道と違い
    ///     陣営ルール (CTA / AFKシールド / マッドメイト↔インポスター等) もきちんと通る。
    /// </summary>
    /// <returns>true = 攻撃が成立する。呼び出し側が自分のやり方で殺してよい。</returns>
    public static bool PassesGate(PlayerControl killer, PlayerControl target, bool check = false, AttackKind kind = AttackKind.Murder)
    {
        if (!AmongUsClient.Instance.AmHost) return false;

        if (!target) target = killer;

        if (CustomTeamManager.AreInSameCustomTeam(killer.PlayerId, target.PlayerId) && !CustomTeamManager.IsSettingEnabledForPlayerTeam(killer.PlayerId, CTAOption.KillEachOther))
        {
            Notify("SameCTATeam");
            return false;
        }

        if (AFKDetector.ShieldedPlayers.Contains(target.PlayerId))
        {
            Notify("AFKShielded");
            return false;
        }

        if ((killer.Is(CustomRoles.Jackal) && target.Is(CustomRoles.Sidekick) && !Options.JackalCanKillSidekick.GetBool()) ||
            (killer.Is(CustomRoles.Sidekick) && target.Is(CustomRoles.Jackal) && !Options.SidekickCanKillJackal.GetBool()) ||
            (killer.Is(CustomRoles.Sidekick) && target.Is(CustomRoles.Sidekick) && !Options.SidekickCanKillSidekick.GetBool()) ||
            (!Options.JackalFactionCanKillEachOther.GetBool() && killer.GetCustomRole().IsJackalTeamMember() && target.GetCustomRole().IsJackalTeamMember()
             && (killer.GetCustomRole() is CustomRoles.JackalHadouHo or CustomRoles.Tama or CustomRoles.NecroJackal or CustomRoles.JackalBusker or CustomRoles.SandboxJackal or CustomRoles.JackalPolice
                 || target.GetCustomRole() is CustomRoles.JackalHadouHo or CustomRoles.Tama or CustomRoles.NecroJackal or CustomRoles.JackalBusker or CustomRoles.SandboxJackal or CustomRoles.JackalPolice
                 || (killer.Is(CustomRoles.Jackal) && target.Is(CustomRoles.Jackal)))))
        {
            Notify("JackalSidekick");
            return false;
        }

        if (!Virus.ContagiousPlayersCanKillEachOther.GetBool() && target.Is(CustomRoles.Contagious) && killer.Is(CustomRoles.Contagious))
        {
            Notify("ContagiousPlayers");
            return false;
        }

        // Braid はコンビネーション相方の Driver との間では通常のクルーと同じ扱い (この汎用 Madmate ガードの対象外)。
        if (killer.IsMadmate() && !killer.Is(CustomRoles.Braid) && target.Is(CustomRoleTypes.Impostor) && !Options.MadmateCanKillImp.GetBool())
        {
            Notify("MadmateKillImpostor");
            return false;
        }

        if (killer.Is(CustomRoleTypes.Impostor) && target.IsMadmate() && !target.Is(CustomRoles.Braid) && !Options.ImpCanKillMadmate.GetBool())
        {
            Notify("ImpostorKillMadmate");
            return false;
        }

        if (killer.Is(CustomRoleTypes.Coven) && target.Is(CustomRoleTypes.Coven))
        {
            Notify("CovenKillEachOther");
            return false;
        }

        if (killer.Is(CustomRoleTypes.Coven) && target.Is(CustomRoles.Entranced) && !Siren.CovenCanKillEntranced.GetBool())
        {
            Notify("CovenKillEntranced");
            return false;
        }

        if (killer.Is(CustomRoles.Entranced) && target.Is(CustomRoleTypes.Coven) && !Siren.EntrancedCanKillCoven.GetBool())
        {
            Notify("EntrancedKillCoven");
            return false;
        }

        if (killer.Is(CustomRoles.Faction) && target.Is(CustomRoles.Faction) && Faction.CantKillFaction.GetBool())
        {
            Notify("FactionKillEachOther");
            return false;
        }

        if (!OneWolf.OnCheckMurder(killer, target))
        {
            Notify("OneWolfKillEachOther");
            return false;
        }

        if (!Tired.CheckMurderLimit(killer.PlayerId))
        {
            Notify("TiredReachedMaxKillsPerRound");
            return false;
        }
        
        if (!Summoner.OnAnyoneCheckMurder(killer, target)) 
        {
            Notify("SummonerCantKillCoven");
            return false;
        }

        // ここから下は「役職の守り」。上の陣営ルールと違い、攻撃レベルが上回れば貫ける。
        // 貫いた守りは呼ばないので、身代わり死・反撃・回数消費も起きない (spec §4-4)。
        int atk = AttackDefense.GetAttackPower(killer, kind);

        // 他役職から与えられた保護はまとめて強力 (Lv2)。
        // ⚠️ Farmer 以下の6つは `!Xxx.OnAnyoneCheckMurder(...)` と呼び出し規約が反転している。
        // 打診 (check) を渡す先は副作用を持つものだけ。残りは素の照会なので渡す必要がない。
        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) &&
            ((Romantic.PartnerId == target.PlayerId && Romantic.IsPartnerProtected) ||
             Medic.OnAnyoneCheckMurder(killer, target, check) ||
             Randomizer.IsShielded(target) ||
             Aid.ShieldedPlayers.ContainsKey(target.PlayerId) ||
             Blessed.ShieldActive.Contains(target.PlayerId) ||
             Benefactor.ShieldedPlayers.Contains(target.PlayerId) ||
             Gaslighter.IsShielded(target) ||
             !Farmer.OnAnyoneCheckMurder(target) ||
             !PotionMaster.OnAnyoneCheckMurder(target) ||
             !Grappler.OnAnyoneCheckMurder(target, check) ||
             !Adventurer.OnAnyoneCheckMurder(target, check) ||
             !Sentinel.OnAnyoneCheckMurder(killer, check) ||
             !ToiletMaster.OnAnyoneCheckMurder(killer, target, check)))
        {
            Notify("SomeSortOfProtection");
            return false;
        }

        // 鉢植え・ソーシャライトは消費型なので基本 (Lv1)。
        if (!AttackDefense.Pierces(atk, AttackDefense.Basic) && !Gardener.OnAnyoneCheckMurder(killer, target, check))
        {
            Notify("GardenerPlantNearby");
            return false;
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Basic) && !Socialite.OnAnyoneCheckMurder(killer, target, check))
        {
            Notify("SocialiteTarget");
            return false;
        }

        if (Penguin.IsVictim(killer))
        {
            Notify("PenguinVictimKill");
            return false;
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) && Mathematician.State.ProtectedPlayerId == target.PlayerId)
        {
            Notify("MathematicianProtected");
            return false;
        }

        if (killer.Is(CustomRoles.Renegade) && target.Is(CustomRoleTypes.Impostor))
        {
            Notify("RenegadeKillImpostor");
            return false;
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) && !Bodyguard.OnAnyoneCheckMurder(killer, target, check))
        {
            Notify("BodyguardProtected");
            return false;
        }

        if (Echo.On && !AttackDefense.Pierces(atk, AttackDefense.Powerful))
        {
            foreach (Echo echo in Echo.Instances)
            {
                if (echo.EchoPC.shapeshiftTargetPlayerId == target.PlayerId)
                {
                    // 打診で入れ替えを戻すと、撃たない相手の照準だけで身代わりが死ぬ。
                    if (!check) echo.OnTargetCheckMurder(killer, target);

                    return false;
                }
            }
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) && GhostRolesManager.AssignedGhostRoles.Values.Any(x => x.Instance is GA ga && ga.ProtectionList.Contains(target.PlayerId)))
        {
            Notify("GAGuarded");

            if (!check && killer.AmOwner)
                Achievements.Type.IForgotThisRoleExists.CompleteAfterGameEnd();

            return false;
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) && AsistingAngel.IsShielding(target.PlayerId))
        {
            Notify("GAGuarded");
            return false;
        }

        if (!AttackDefense.Pierces(atk, AttackDefense.Powerful) && SoulHunter.IsSoulHunterTarget(killer.PlayerId) && target.Is(CustomRoles.SoulHunter))
        {
            Notify("SoulHunterTargetNotifyNoKill");
            return false;
        }

        if (killer.IsRoleBlocked())
        {
            killer.Notify(BlockedAction.Kill.GetBlockNotify());
            return false;
        }

        if (killer.Is(CustomRoles.Traitor) && target.Is(CustomRoleTypes.Impostor))
        {
            Notify("TraitorKillImpostor");
            return false;
        }

        if (!check && Jackal.On && Jackal.ResetKillCooldownWhenSbGetKilled.GetBool() && !killer.Is(CustomRoles.Sidekick) && !target.Is(CustomRoles.Sidekick) && !killer.Is(CustomRoles.Jackal) && !target.Is(CustomRoles.Jackal) && !GameStates.IsMeeting)
            Jackal.AfterPlayerDiedTask(killer);

        // 打診では乱数を振らない。照準表示から毎フレーム振り直すと、確率で防ぐ能力が実質0%に溶ける。
        if (!check && target.Is(CustomRoles.Lucky) && !AttackDefense.Pierces(atk, AttackDefense.Basic))
        {
            if (IRandom.Instance.Next(0, 100) < Options.LuckyProbability.GetInt())
            {
                // アドオンのラッキーは消費されないので、毎フレーム攻められると合図だけが洪水になる。
                AttackDefense.ResetBlockedAttackerCooldown(killer, 15f);
                return false;
            }
        }

        // 十字軍の身代わりは強力 (Lv2)。
        // ⚠️ Pestilence だけは貫かずに従来の「逆に十字軍が死んで守られた側は生き残る」分岐へ残す
        //    (梯子どおり貫かせると、この守り自体が消えて守られた側が死ぬ = 既存挙動の破壊になる)。
        // ⚠️ KillingMachine の名指し除外は撤去済み。「シールドを貫く」設定が入っていれば
        //    攻撃が Lv3 になってこのブロック自体に入らないので、除外は梯子が代わりに表している。
        //    設定を切った時は普通の Lv1 攻撃として身代わりが成立するのが正しい。
        if (Crusader.ForCrusade.Contains(target.PlayerId) &&
            (killer.Is(CustomRoles.Pestilence) || !AttackDefense.Pierces(atk, AttackDefense.Powerful)))
        {
            foreach (PlayerControl player in Main.EnumeratePlayerControls())
            {
                if (player.Is(CustomRoles.Crusader) && player.IsAlive())
                {
                    // 身代わりが成立するかどうかだけを答え、誰も死なせない。
                    if (check) return false;

                    switch (killer.Is(CustomRoles.Pestilence))
                    {
                        case false:
                            if (!AttackDefense.Retaliate(player, killer)) return false;

                            player.Kill(killer);
                            Crusader.ForCrusade.Remove(target.PlayerId);
                            killer.RpcGuardAndKill(target);
                            return false;
                        case true:
                            killer.Kill(player);
                            Crusader.ForCrusade.Remove(target.PlayerId);
                            target.RpcGuardAndKill(killer);
                            Main.PlayerStates[player.PlayerId].deathReason = PlayerState.DeathReason.PissedOff;
                            return false;
                    }
                }
            }
        }

        switch (target.GetCustomRole())
        {
            case CustomRoles.Medic when !check:
                Medic.IsDead(target);
                break;
            case CustomRoles.Spiritcaller when Spiritcaller.Protected && !AttackDefense.Pierces(atk, AttackDefense.Powerful):
                if (check) return false;

                killer.RpcGuardAndKill(target);
                Notify("SomeSortOfProtection");
                return false;
        }

        if (MeetingStates.FirstMeeting && Main.ShieldPlayer == target.FriendCode && !string.IsNullOrWhiteSpace(target.FriendCode))
        {
            if (check) return false;

            Main.ShieldPlayer = string.Empty;
            killer.SetKillCooldown(15f);
            killer.Notify(GetString("TriedToKillLastGameFirstKill"), 10f);
            return false;
        }

        if (Options.MadmateSpawnMode.GetInt() == 1 && Main.MadmateNum < CustomRoles.Madmate.GetCount() && target.CanBeMadmate())
        {
            if (check) return false;

            Main.MadmateNum++;
            target.RpcSetCustomRole(CustomRoles.Madmate);
            ExtendedPlayerControl.RpcSetCustomRole(target.PlayerId, CustomRoles.Madmate);
            var sender = CustomRpcSender.Create("RpcCheckAndMurder - Madmate", SendOption.Reliable);
            sender.Notify(target, ColorString(GetRoleColor(CustomRoles.Madmate), GetString("BecomeMadmateCuzMadmateMode")), out sender);
            sender.RpcGuardAndKill(target, killer);
            sender.RpcGuardAndKill(target, target);
            sender.RpcGuardAndKill(killer, target);
            sender.SetKillCooldown(killer);
            sender.SendMessage();
            Logger.Info($"Add-on assigned: {target?.Data?.PlayerName} = {target.GetCustomRole()} + {CustomRoles.Madmate}", $"Assign {CustomRoles.Madmate}");
            return false;
        }

        // 防御レベルを宣言している役職は、攻撃が上回った時点で防御処理ごと跳ばす。
        // 呼ばないことで、貫かれた防御が身代わり死・反撃・回数消費を起こさない。
        // 宣言していない役職 (null) は従来通り無条件に呼ぶ。
        if (!AttackDefense.Pierces(killer, target, kind)
            && !Main.PlayerStates[target.PlayerId].Role.OnCheckMurderAsTarget(killer, target, check))
        {
            Notify("SomeSortOfProtection");
            return false;
        }

        if (killer.Is(CustomRoles.Rookie) && MeetingStates.FirstMeeting)
        {
            Notify("RookieKillRoundOne");
            return false;
        }

        return true;

        void Notify(string message) => killer.Notify(ColorString(Color.yellow, GetString("CheckMurderFail") + GetString(message)), 12f);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.MurderPlayer))]
internal static class MurderPlayerPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] MurderResultFlags resultFlags, ref bool __state)
    {
        if (AntiBlackout.SkipTasks || GameStates.IsMeeting || ExileController.Instance) return false;
        if (!GameStates.IsLobby && !GameStates.InGame) return false;

        bool protectedByClient = resultFlags.HasFlag(MurderResultFlags.DecisionByHost) && target.IsProtected();
        bool protectedByHost = resultFlags.HasFlag(MurderResultFlags.FailedProtected);
        bool failed = resultFlags.HasFlag(MurderResultFlags.FailedError);
        __state = !protectedByClient && !protectedByHost && !failed;

        if (__state && !GameStates.IsLobby && (!Main.IntroDestroyed || IntroCutsceneDestroyPatch.PreventKill)) return false;

        Logger.Info($"{__instance.GetNameWithRole()} => {target.GetNameWithRole()} - {nameof(protectedByClient)}: {protectedByClient}, {nameof(protectedByHost)}: {protectedByHost}, {nameof(failed)}: {failed}", "MurderPlayer");

        if (!GameStates.IsLobby) RandomSpawn.CustomNetworkTransformHandleRpcPatch.HasSpawned.Add(__instance.PlayerId);

        if (!GameStates.IsLobby && !target.IsProtected() && !Doppelganger.DoppelVictim.ContainsKey(target.PlayerId) && !Autoscopy.OriginalNames.ContainsKey(target.PlayerId) && !Camouflage.ResetSkinAfterDeathPlayers.Contains(target.PlayerId))
        {
            Camouflage.ResetSkinAfterDeathPlayers.Add(target.PlayerId);
            LateTask.New(() => Camouflage.RpcSetSkin(target, true), 0.2f, log: false);
        }

        return true;
    }

    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, bool __state)
    {
        if (!__instance || !target || __instance.PlayerId >= 200 || target.PlayerId >= 200 || !__state) return;
        if (GameStates.IsLobby) return;

        if (target.AmOwner) RemoveDisableDevicesPatch.UpdateDisableDevices();

        if (!target.Data.IsDead || !AmongUsClient.Instance.AmHost) return;
        if (Overkiller.OverkillerDeadPlayerList.Contains(target.PlayerId) || (__instance.AmOwner && __instance.Is(CustomRoles.SoulCollector))) return;

        PlayerControl killer = __instance; // Alternative variable

        try
        {
            Infection.OnAnyMurder();
            
            Summoner.OnAnyoneMurder(killer, target);

            // Replacement process when the actual killer and killer are different
            if (Sniper.TryGetSniper(target.PlayerId, ref killer)) Main.PlayerStates[target.PlayerId].deathReason = PlayerState.DeathReason.Sniped;

            if (killer.Is(CustomRoles.Sniper))
            {
                if (!Options.UsePets.GetBool() || Options.UsePhantomBasis.GetBool())
                    killer.RpcResetAbilityCooldown();
                else
                {
                    int cd = Options.DefaultShapeshiftCooldown.GetInt();
                    Main.AbilityCD[killer.PlayerId] = (TimeStamp, cd);
                    SendRPC(CustomRPC.SyncAbilityCD, 1, killer.PlayerId, cd);
                }
            }
        }
        catch (Exception e) { ThrowException(e); }

        if (killer != __instance) Logger.Info($"Real Killer = {killer.GetNameWithRole().RemoveHtmlTags()}", "MurderPlayer");

        if (Main.PlayerStates[target.PlayerId].deathReason == PlayerState.DeathReason.etc)
        {
            // If the cause of death is not specified, it is determined as a normal kill.
            Main.PlayerStates[target.PlayerId].deathReason = PlayerState.DeathReason.Kill;
        }

        // Let’s see if Youtuber was stabbed first
        if (Main.FirstDied == string.Empty && target.Is(CustomRoles.Youtuber))
        {
            CustomSoundsManager.RPCPlayCustomSoundAll("Congrats");
            CustomWinnerHolder.SetWinnerOrAdditonalWinner(CustomWinner.Youtuber);
            CustomWinnerHolder.WinnerIds.Add(target.PlayerId);
        }

        try
        {
            Postman.CheckAndResetTargets(target, true);

            if (target.Is(CustomRoles.Beartrap) && killer != target) killer.BeartrapKilled(target);

            {
                Witness.AllKillers.Add(killer.PlayerId);
                PlayerControl killer1 = killer;
                LateTask.New(() => Witness.AllKillers.Remove(killer1.PlayerId), Options.WitnessTime.GetInt(), log: false);
            }

            killer.AddKillTimerToDict();

            switch (target.GetCustomRole())
            {
                case CustomRoles.Lightning when killer != target:
                    Roles.Lightning.MurderPlayer(killer, target);
                    break;
                case CustomRoles.Bane when killer != target:
                    Bane.OnKilled(killer);
                    break;
                case CustomRoles.Markseeker:
                    Markseeker.OnDeath(target);
                    break;
            }
        }
        catch (Exception e) { ThrowException(e); }

        try { Main.PlayerStates[killer.PlayerId].Role.OnMurder(killer, target); }
        catch (Exception e) { ThrowException(e); }

        try { Mimic.OnMurder(killer, target); }
        catch (Exception e) { ThrowException(e); }

        try { Eclipsed.OnMurder(killer, target); }
        catch (Exception e) { ThrowException(e); }

        try
        {
            Tired.OnMurder(killer.PlayerId);

            Chef.SpitOutFood(killer);
        
            EvilTracker.OnAnyoneMurder(killer, target);
            
            Berserker.OnAnyoneMurder(killer);
            
            Empress.OnAnyoneMurder(killer);

            Android.OnAnyoneMurder(killer, target);

            InSender.OnAnyoneMurder(killer, target);

            Gasp.OnAnyoneMurder(killer, target);

            OneWolf.OnMurderPlayer(killer, target);

            if (Options.CurrentGameMode == CustomGameMode.Speedrun)
                Speedrun.ResetTimer(killer);

            if (killer.Is(CustomRoles.Stealer) && killer.PlayerId != target.PlayerId)
                killer.Notify(string.Format(GetString("StealerGetVote"), ((Main.EnumeratePlayerControls().Count(x => x.GetRealKiller()?.PlayerId == killer.PlayerId) + 1) * Options.VotesPerKill.GetFloat()).ToString("0.0#####")));

            if (killer.Is(CustomRoles.Pickpocket) && killer.PlayerId != target.PlayerId)
                killer.Notify(string.Format(GetString("PickpocketGetVote"), ((Main.EnumeratePlayerControls().Count(x => x.GetRealKiller()?.PlayerId == killer.PlayerId) + 1) * Pickpocket.VotesPerKill.GetFloat()).ToString("0.0#####")));

            if (killer.Is(CustomRoles.Deadlined)) Deadlined.SetDone(killer);

            if (target.Is(CustomRoles.Avenger))
            {
                PlayerControl[] pcList = Main.EnumerateAlivePlayerControls().Where(x => x.PlayerId != target.PlayerId).ToArray();
                PlayerControl rp = pcList.RandomElement();
                if (!rp.Is(CustomRoles.Pestilence)) rp.Suicide(PlayerState.DeathReason.Revenge, target);
            }

            if (target.Is(CustomRoles.Bait))
            {
                var realKiller = target.GetRealKiller();
                if (realKiller) killer = realKiller;
            
                if (killer.AmOwner && Main.PlayerStates.TryGetValue(killer.PlayerId, out var ks) && ks.GetKillCount() <= 1)
                    Achievements.Type.OhNo.CompleteAfterGameEnd();
            
                if (target != killer && !killer.Is(CustomRoles.KillingMachine) && !killer.Is(CustomRoles.Focused))
                {
                    killer.RPCPlayCustomSound("Congrats");
                    target.RPCPlayCustomSound("Congrats");
                    float delay;

                    if (Options.BaitDelayMax.GetFloat() < Options.BaitDelayMin.GetFloat())
                        delay = 0f;
                    else
                        delay = IRandom.Instance.Next((int)Options.BaitDelayMin.GetFloat(), (int)Options.BaitDelayMax.GetFloat() + 1);

                    delay = Math.Max(delay, 0.15f);
                    if (delay > 0.15f && Options.BaitDelayNotify.GetBool()) killer.Notify(ColorString(GetRoleColor(CustomRoles.Bait), string.Format(GetString("KillBaitNotify"), (int)delay)), delay);

                    Logger.Info($"{killer.GetNameWithRole().RemoveHtmlTags()} killed Bait => {target.GetNameWithRole().RemoveHtmlTags()}", "MurderPlayer");

                    LateTask.New(() =>
                    {
                        if (GameStates.IsInTask)
                        {
                            if (!Options.ReportBaitAtAllCost.GetBool())
                                killer.CmdReportDeadBody(target.Data);
                            else
                                // Bait の自己通報は「本物」扱い (synthetic:false)。
                                // OFF 側 (上の CmdReportDeadBody) と挙動を揃える。
                                killer.NoCheckStartMeeting(target.Data, true, synthetic: false);
                        }
                    }, delay, "Bait Self Report");
                }
            }
        }
        catch (Exception e) { ThrowException(e); }

        target.SetRealKiller(killer, true);

        try { AfterPlayerDeathTasks(target); }
        catch (Exception e) { ThrowException(e); }

        Main.PlayerStates[target.PlayerId].SetDead();
        Akazukin.OnAnyMurder(killer, target);
        CountAlivePlayers(true);

        if (Options.CurrentGameMode == CustomGameMode.Standard)
        {
            __instance.MarkDirtySettings();
            target.MarkDirtySettings();
            Main.Instance.StartCoroutine(NotifyEveryoneAsync(false));
        }

        Statistics.OnMurder(killer, target);
    }
}

// Triggered when the shapeshifter selects a target
[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CheckShapeshift))]
internal static class CheckShapeshiftPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] bool shouldAnimate)
    {
        if (!AmongUsClient.Instance.AmHost) return true;
        if (ShapeshiftPatch.ProcessShapeshift(__instance, target))
        {
            bool animated = shouldAnimate
                && !Options.DisableShapeshiftAnimations.GetBool()
                && !Options.DisableAllShapeshiftAnimations.GetBool()
                && !__instance.GetCustomRole().IsNoAnimationShifter();
            __instance.RpcShapeshift(target, animated);
        }
        return false;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CmdCheckShapeshift))]
internal static class CmdCheckShapeshiftPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] bool shouldAnimate)
    {
        return CheckShapeshiftPatch.Prefix(__instance, target, shouldAnimate);
    }
}

// Triggered when the egg animation starts playing
[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.Shapeshift))]
internal static class ShapeshiftPatch
{
    // SyncOutfitData の見た目リフレッシュ用 self-Shapeshift 呼び出し中は true。
    // 本物の変身/解除ではなく単なる外見更新なので、Prefix の Shiftguard 通知・Sentry/Adventurer ループを発火させない。
    public static bool SuppressSideEffects;

    public static bool ProcessShapeshift(PlayerControl shapeshifter, PlayerControl target)
    {
        if (MeetingHud.Instance && MeetingHud.Instance.state == MeetingHud.MeetingStates.Results) return true;
        
        bool meetingSS = Options.UseMeetingShapeshift.GetBool() && GameStates.IsMeeting;
        if ((!Main.ProcessShapeshifts && !meetingSS) || shapeshifter.PlayerId >= 200) return true;

        if (AntiBlackout.SkipTasks)
        {
            Logger.Info("Shapeshift while AntiBlackOut protection is in progress, shapeshift canceled", "Shapeshift");
            return false;
        }

        if (!shapeshifter || !target)
        {
            // 計器: 非モッド客の推測メニュー配線が未解明。target=null の素通り
            // (despawn 済みghost行タップ疑い) がバニラ処理へ落ちる瞬間を可視化する
            Logger.Info($"null pass-through: shifter={(shapeshifter ? shapeshifter.PlayerId.ToString() : "null")} target={(target ? target.PlayerId.ToString() : "null")} meetingSS={meetingSS}", "MeetingSSProbe");
            return true;
        }

        // ⚠️ この meetingSS ディスパッチは CNO 拒否 (下の PlayerId >= 200) より前に置くこと。
        // 推測メニューは選択肢の行を ShapeshiftMenuElement (CNO) で増設し、その netId を
        // NetIdToRawDisplay に登録して「CNO 行のタップ = 選択肢の選択」として解釈する設計 —
        // 2026-07-29 の緩和で CNO 拒否がこのブロックより前に入り、会議中の
        // CNO 行タップが全て無反応 (reject) になってメニューが操作不能だった。
        // 未知の netId は GuessManager.TryGetDisplay 側が Reset() に落とすので素通しして安全。
        if (AmongUsClient.Instance.AmHost && meetingSS)
        {
            // 計器: クライアントがタップした行の実体 (pid/netId) を記録 —
            // 「CNO行タップがどの host オブジェクトとして届くか」が未解明 (00:08 のミ選択が旧ゲートを通った謎)
            Logger.Info($"meetingSS dispatch: shifter={shapeshifter.PlayerId} target=pid:{target.PlayerId}/net:{target.NetId} hudState={MeetingHud.Instance.state}", "MeetingSSProbe");

            if ((MeetingHud.Instance.state is MeetingHud.MeetingStates.Discussion or MeetingHud.MeetingStates.Voted or MeetingHud.MeetingStates.NotVoted)
                && Main.PlayerStates.TryGetValue(shapeshifter.PlayerId, out PlayerState meetingShapeshifterState))
                meetingShapeshifterState.Role.OnMeetingShapeshift(shapeshifter, target);

            shapeshifter.RpcRejectShapeshift();
            return false;
        }

        // CNO (PlayerId >= 200) は Main.PlayerStates に登録が無い。CNO はホストの AllPlayerControls からは
        // 外れるが非モッド客のローカルには残るため、客の変身メニューの対象として選べてしまい、以降の
        // PlayerStates 参照が KeyNotFoundException になる。
        // 装飾オブジェクトへの変身に正当な用途は無いので、素通し (return true) ではなく拒否する
        // — 通すと RpcShapeshift 経由で Main.CheckShapeshift / AllPlayerNames 側へ問題が移るだけ
        // (会議中の推測メニュー行は上の meetingSS ブロックで処理済み — ここに届くのはタスク中のみ)
        if (target.PlayerId >= 200)
        {
            Logger.Info($"CNO-target reject: shifter={shapeshifter.PlayerId} target=pid:{target.PlayerId}/net:{target.NetId} meetingSS={meetingSS}", "MeetingSSProbe");
            shapeshifter.RpcRejectShapeshift();
            return false;
        }

        Logger.Info($"{shapeshifter.GetNameWithRole()} => {target.GetNameWithRole()}", "Shapeshift");

        bool shapeshifting = shapeshifter.PlayerId != target.PlayerId;

        CustomRoles role = shapeshifter.GetCustomRole();

        if (AmongUsClient.Instance.AmHost && shapeshifting)
        {
            if (!Rhapsode.CheckAbilityUse(shapeshifter) || Stasis.IsTimeFrozen || TimeMaster.Rewinding || IntroCutsceneDestroyPatch.PreventKill)
            {
                shapeshifter.RpcRejectShapeshift();
                return false;
            }

            if (shapeshifter.Is(CustomRoles.Trainee) && MeetingStates.FirstMeeting)
            {
                shapeshifter.Notify(GetString("TraineeNotify"));
                shapeshifter.RpcRejectShapeshift();
                return false;
            }
        }

        Main.CheckShapeshift[shapeshifter.PlayerId] = shapeshifting;
        Main.ShapeshiftTarget[shapeshifter.PlayerId] = target.PlayerId;

        if (!AmongUsClient.Instance.AmHost) return true;

        if (!shapeshifting) Camouflage.RpcSetSkin(shapeshifter);
        else
        {
            PlagueBearer.CheckAndSpreadInfection(shapeshifter, target);
            PlagueBearer.CheckAndSpreadInfection(target, shapeshifter);
        }

        if (Main.PlayerStates.TryGetValue(target.PlayerId, out PlayerState targetState) && targetState.Role is Veteran veteran && Veteran.VeteranAlertActivatesOnNonKillingInteractions.GetBool())
            veteran.OnCheckMurderAsTarget(shapeshifter, target);

        var isSSneeded = shapeshifter.IsAlive();

        if (!Pelican.IsEaten(shapeshifter.PlayerId) && !GameStates.IsVoting && isSSneeded && Main.PlayerStates.TryGetValue(shapeshifter.PlayerId, out PlayerState shapeshifterState))
            isSSneeded = shapeshifterState.Role.OnShapeshift(shapeshifter, target, shapeshifting);
        else if (EkrManager.IsEkrShapeshiftBasis(role))
            // 役職メーカーの「だれかを えらぶ」はボタンを借りているだけなので、能力が発火しない状況
            // (捕食中・投票中) でも本物の変身だけは通さない。ここを外すと押下が素通りして実際に変身する。
            isSSneeded = false;

        bool forceCancel = role.ForceCancelShapeshift() || !shapeshifter.IsAlive();

        if (Changeling.ChangedRole.TryGetValue(shapeshifter.PlayerId, out bool changed) && changed && shapeshifter.GetRoleTypes() != RoleTypes.Shapeshifter)
        {
            forceCancel = true;
            isSSneeded = false;
        }

        bool shouldCancel = Options.DisableShapeshiftAnimations.GetBool();
        bool shouldAlwaysCancel = shouldCancel && Options.DisableAllShapeshiftAnimations.GetBool();
        bool doSSwithoutAnim = isSSneeded && shouldAlwaysCancel;

        doSSwithoutAnim |= isSSneeded && role.IsNoAnimationShifter();
        isSSneeded &= !shouldAlwaysCancel;
        forceCancel |= shouldAlwaysCancel;
        isSSneeded &= !doSSwithoutAnim;

        // Forced rewriting in case the name cannot be corrected due to the timing of unshifting being off.
        if (!shapeshifting && !shapeshifter.Is(CustomRoles.Glitch) && isSSneeded)
            LateTask.New(() => Main.Instance.StartCoroutine(NotifyEveryoneAsync()), 1.2f, "ShapeShiftNotify");

        if (!(shapeshifting && doSSwithoutAnim) && !isSSneeded && !Swapster.FirstSwapTarget.ContainsKey(shapeshifter.PlayerId) && !Transporter.FirstSwapTarget.ContainsKey(shapeshifter.PlayerId))
            LateTask.New(shapeshifter.RpcResetAbilityCooldown, 0.01f, log: false);

        if (!isSSneeded)
        {
            if (!doSSwithoutAnim) Main.CheckShapeshift[shapeshifter.PlayerId] = false;
            shapeshifter.RpcRejectShapeshift();
            NotifyRoles(SpecifySeer: shapeshifter, SpecifyTarget: shapeshifter);
        }

        if (doSSwithoutAnim)
        {
            shapeshifter.RpcShapeshift(target, false);
            return false;
        }


        bool animated = isSSneeded || (!shouldCancel && !forceCancel) || (!shapeshifting && !shouldAlwaysCancel);
        Statistics.OnShapeshift(shapeshifter, shapeshifting, animated);
        return animated;
    }

    // Tasks that should run when someone performs a shapeshift (with the egg animation) should be here.
    public static void Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] bool shouldAnimate)
    {
        // SyncOutfitData の見た目リフレッシュ中は副作用 (Shiftguard 通知/Sentry/Adventurer ループ) をスキップ
        if (SuppressSideEffects) return;

        // CNO (PlayerId >= 200) の変身は CreateNetObject が見た目を入れるための内部トリックであって
        // 本物の変身ではない。ここを通すと Adventurer.OnAnyoneShapeshiftLoop が CNO を「変身した誰か」と
        // 誤認して新しい AdventurerItem (= 別の CNO) を生成し、その生成がまた Shapeshift を撃つ、という
        // 自己増殖ループになり毎秒数十体の PlayerControl スポーンで公式鯖に Hacking キックされる
        // (2026-07-30 実機: 生成位置が全て CNO のマップ外座標 (50,50) だったことで確定)。
        // ProcessShapeshift (同クラス L918) は既に同じ境界で弾いており、こちらが取り残されていた。
        if (!Main.ProcessShapeshifts || !GameStates.IsInTask || !__instance || !target || __instance.PlayerId >= 200) return;

        if (AmongUsClient.Instance.AmHost && shouldAnimate)
        {
            LateTask.New(() =>
            {
                if (!__instance || !target) return;
                if (ReportDeadBodyPatch.MeetingStarted || GameStates.IsMeeting) return;

                __instance.RpcSetName(Main.AllPlayerNames[target.PlayerId]);
                NotifyRoles(SpecifyTarget: __instance, NoCache: true);
            }, 1.2f, "ShapeshiftPatch - Force Name");
        }

        bool shapeshifting = __instance.PlayerId != target.PlayerId;

        foreach (PlayerControl pc in Main.EnumerateAlivePlayerControls())
        {
            PlainShipRoom plainShipRoom = pc.GetPlainShipRoom();
            string room = GetString(plainShipRoom ? plainShipRoom.RoomId.ToString() : "Outside");
            if (pc.Is(CustomRoles.Shiftguard)) pc.Notify($"[<#00ffa5>{room}</color>] {GetString(shapeshifting ? "ShiftguardNotifySS" : "ShiftguardNotifyUnshift")}");

            switch (Main.PlayerStates[pc.PlayerId].Role)
            {
                case Adventurer av when shapeshifting:
                    Adventurer.OnAnyoneShapeshiftLoop(av, __instance);
                    break;
                case Roles.Sentry st:
                    st.OnAnyoneShapeshiftLoop(__instance, target);
                    break;
            }
        }
    }

    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target)
    {
        // ホストの演出 (ExplosionFx) が同じ見た目を描く CNO は、演出を受け取るモッド客でも出さない (出すと二重に描かれる)。
        // 変身先の名前の印で見分ける。可視化の MurderPlayer で客自身の見た目の体が出るので、名前だけでなく体ごと隠す (2026-10-14 実機)
        if (!AmongUsClient.Instance.AmHost && target && target.Data && __instance.Pointer != target.Pointer)
        {
            try
            {
                string shownName = target.Data.Outfits[PlayerOutfitType.Default].PlayerName;
                if (shownName != null && shownName.StartsWith(CustomNetObject.HostFxNamePrefix, StringComparison.Ordinal))
                {
                    if (__instance.PlayerId >= 200) CustomNetObject.HiddenCnoNetIds.Add(__instance.NetId);
                    __instance.transform.FindChild("Names").FindChild("NameText_TMP").gameObject.SetActive(false);
                    __instance.Visible = false;
                    SpriteRenderer hostFxBody = __instance.cosmetics.currentBodySprite.BodySprite;
                    if (hostFxBody) hostFxBody.enabled = false;
                    return;
                }
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }

        // 色覚補助の色名 (「レッド」等) はホストが CNO 生成時に消すだけなので、モッド客の画面では残って CNO の横に出る。
        // 客も見た目を受け取ったこの時点で同じく消す
        if (__instance.PlayerId >= 200 && !AmongUsClient.Instance.AmHost)
        {
            TMPro.TextMeshPro cbText = __instance.cosmetics ? __instance.cosmetics.colorBlindText : null;
            if (cbText) cbText.color = Color.clear;
        }

        // Set CNO name visible for modded clients after shapeshift
        // ⚠️ Hide() でホストから隠した CNO は対象外にする。スプライト適用の Shapeshift はこの Postfix を
        // 必ず通るため、無条件に出すと onlyVisibleTo 指定の CNO (Druid の探知機 / Whisperer の魂) が
        // 保持者以外のホストにも見えてしまう
        if (__instance.PlayerId >= 200 && !CustomNetObject.IsHiddenFromHost(__instance.PlayerId))
            __instance.transform.FindChild("Names").FindChild("NameText_TMP").gameObject.SetActive(true);

        // モッド客の画面では CNO の Visible が prefab 既定の false のまま残り、体が描画されない (2026-09-27 実測)。
        // スプライト文字の CNO は名前だけ出せば足りるが、分身のように見た目がプレイヤーの CNO は体も起こす
        // (ホスト側 CustomNetObject.EnsureHostVisible と同じ処理)。見た目用の Data 書き換え → Shapeshift → Data 復元は
        // 1 パケットで順に処理されるので、ここで読む target の名前がその CNO に載せた見た目の名前になる。
        if (__instance.PlayerId >= 200 && !AmongUsClient.Instance.AmHost && target && target.Data)
        {
            try
            {
                string shownName = target.Data.Outfits[PlayerOutfitType.Default].PlayerName;
                if (shownName != null && shownName.StartsWith(CustomNetObject.SpriteNamePrefix, StringComparison.Ordinal))
                {
                    // 文字スプライトの CNO は体を見せない。ホストは生成時に体の色を消すが、客は Visible=false で隠すだけなので、
                    // 本人の死後に本編が Visible=true へ書き戻すと既定の体が文字の下に出る。ホストと同じく色も消しておく
                    SpriteRenderer spriteBody = __instance.cosmetics.currentBodySprite.BodySprite;
                    if (spriteBody) spriteBody.color = Color.clear;
                    return;
                }

                if (!__instance.Visible) __instance.Visible = true;
                SpriteRenderer body = __instance.cosmetics.currentBodySprite.BodySprite;
                if (body && !body.enabled) body.enabled = true;
            }
            catch (Exception e) { Utils.ThrowException(e); }
        }
    }
}

// 隠した CNO を本編が Visible=true に書き戻すのを止める。この端末の本人が死んだ後、本編は約 2 フレームごとに全 PlayerControl の
// Visible を true にし直す (名前表示も戻る) ので、生成時に 1 回隠すだけだと演出と CNO が二重に見える (2026-10-20 実機・ホストも客も)
[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.Visible), MethodType.Setter)]
internal static class PlayerControlVisiblePatch
{
    public static void Prefix(PlayerControl __instance, ref bool value)
    {
        if (!value || CustomNetObject.HiddenCnoNetIds.Count == 0) return;
        if (CustomNetObject.HiddenCnoNetIds.Contains(__instance.NetId) && __instance.PlayerId >= 200) value = false;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcShapeshift))]
internal static class RpcShapeshiftPatch
{
    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] bool shouldAnimate)
    {
        Main.CheckShapeshift[__instance.PlayerId] = __instance.PlayerId != target.PlayerId;
        Main.ShapeshiftIsAnimated[__instance.PlayerId] = shouldAnimate;

        if (__instance.Is(CustomRoles.Morphling) && __instance.IsNonHostModdedClient())
            SendRPC(CustomRPC.SyncRoleData, __instance.PlayerId, __instance.PlayerId, Main.CheckShapeshift[__instance.PlayerId]);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.ReportDeadBody))]
internal static class ReportDeadBodyPatch
{
    public static HashSet<byte> AlreadyReportedBodies = [];

    /// <summary>
    /// ダミー撃破で撒いた偽死体の実体 ID。CNO は Data を持たず <see cref="Utils.RpcCreateDeadBody"/> の親に
    /// なれないため、親には撃破した実プレイヤーを借りている。その借り物の死体が通報されると存在しない
    /// 事件で会議が開いてゲームが壊れるので、ここで遮断する。
    /// ⚠️ キーは **死体1体ごとの実体** であること。
    /// ・親の PlayerId で持つと、同じ人物を親に借りている無関係な偽死体システム (トラップスターの罠死体 =
    ///   生存者を無作為に親にする / 赤ずきんの捕食 = 現場に死体だけ残して本人はマップ外へ運ばれる) まで巻き添えで通報
    ///   不能になる。どちらも「見つけて通報させる」のが役職の核なので無音で機能停止する。
    /// ・座標で持つと、ダミーが湧くのはスポーン地点周辺 (= 人が集まる定番スポット) なので、同じ場所で
    ///   起きた本物のキルの死体を誤って遮断する (「本当に死んだのに誰も通報できない」)。
    /// 会議で vanilla が全死体を破棄するため、登録簿も会議開始時に空にする。
    /// </summary>
    public static HashSet<int> DummyCorpseBodyIds = [];

    /// <summary>この死体がダミー撃破由来か。</summary>
    public static bool IsDummyCorpse(DeadBody body)
    {
        return body && DummyCorpseBodyIds.Count > 0 && DummyCorpseBodyIds.Contains(body.GetInstanceID());
    }

    /// <summary>
    /// 生存プレイヤーを親に借りて撒いた偽死体の実体 ID (トラップスターの罠死体 / EKR の corpse_spawn)。
    /// これらは <see cref="DummyCorpseBodyIds"/> と違い **通報させるのが役職の芸** なので通報は素通しするが、
    /// 未通報のまま会議が来ると <see cref="AlreadyReportedBodies"/> へ借りた人の PlayerId が永久登録され、
    /// その人が本当に死んだときの死体が二度と通報できなくなる (解除は蘇生4経路のみ)。会議開始時の
    /// union からはこの集合を除外する。
    /// ⚠️ キーは死体1体ごとの実体 ID — 親の PlayerId や座標で持つと巻き添えが出る理由は上の注記と同じ。
    /// </summary>
    public static HashSet<int> BorrowedParentBodyIds = [];

    /// <summary>この死体が生存者を親に借りた偽死体か。</summary>
    public static bool IsBorrowedParentCorpse(DeadBody body)
    {
        return body && BorrowedParentBodyIds.Count > 0 && BorrowedParentBodyIds.Contains(body.GetInstanceID());
    }

    /// <summary>通報しようとしている死体 (= 通報者に最も近い、その親の死体) がダミー由来か。</summary>
    private static bool IsReportingDummyCorpse(PlayerControl reporter, NetworkedPlayerInfo target)
    {
        if (DummyCorpseBodyIds.Count == 0 || !reporter) return false;

        Vector2 reporterPos = reporter.Pos();
        DeadBody nearest = null;
        var nearestDistance = float.MaxValue;

        // vanilla の通報ボタンは「最も近い死体」を対象にするので、同じ選び方を再現する。
        foreach (DeadBody body in Object.FindObjectsOfType<DeadBody>())
        {
            if (!body || body.ParentId != target.PlayerId) continue;

            float distance = Vector2.Distance(reporterPos, body.TruePosition);
            if (distance >= nearestDistance) continue;

            nearestDistance = distance;
            nearest = body;
        }

        return IsDummyCorpse(nearest);
    }
    public static Dictionary<byte, bool> CanReport;
    public static readonly Dictionary<byte, List<NetworkedPlayerInfo>> WaitReport = [];
    public static bool MeetingStarted;

    // (会議安全窓 MeetingSafeAt は 2026-07-17 の TOHK 統一で撤去)
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] NetworkedPlayerInfo target)
    {
        if (GameStates.IsMeeting || MeetingStarted) return false;

        // ロビー装飾死体 (LobbyCorpses) は vanilla DeadBody なので通報可能 — ロビーで通報が通ると
        // StartMeeting がロビーで走り、操作不能 + 会議端末表示 + BGM 停止になる (2026-07-15 実測)。
        // ゲーム外の通報はここで全て遮断する
        if (!GameStates.InGame || GameStates.IsLobby) return false;

        if (Options.DisableMeeting.GetBool()) return false;
        if (Thanos.Snapping) return false;
        if (Options.CurrentGameMode != CustomGameMode.Standard) return false;
        if (Options.DisableReportWhenCC.GetBool() && Camouflage.IsCamouflage) return false;
        if (target && AlreadyReportedBodies.Contains(target.PlayerId)) return false;

        // ダミー撃破の偽死体は通報させない (存在しない事件で会議が開いてしまうため)。
        if (target && IsReportingDummyCorpse(__instance, target))
        {
            Logger.Info($"{__instance.GetNameWithRole().RemoveHtmlTags()} tried to report a dummy corpse — blocked", "ReportDeadBody");
            // 無言で弾くと「通報ボタンが効かない = バグ」と誤解されるので、遮断した理由を本人にだけ返す。
            __instance.Notify(GetString("DummyCorpseReportBlocked"));
            return false;
        }

        // GM ホスト/観戦者の死体はゲーム内に存在しない (RpcExileV2 は死体を残さない)。これを target にした
        // 通報は、ロビー装飾死体 (LobbyCorpses — host が parent) をロード遅延クライアントが持ち越して押した
        // 偽通報 (2026-07-17 18:28/18:52 実測 — 保留窓経由で会議が開き、intro 中の他クライアントを壊した)。
        // WaitReport に積まれる前にここで完全遮断する
        if (target && (target.Object?.Is(CustomRoles.GM) == true || ChatCommands.Spectators.Contains(target.PlayerId) || Main.GM.Value && target.PlayerId == PlayerControl.LocalPlayer.PlayerId))
        {
            Logger.Warn($"{__instance.GetNameWithRole().RemoveHtmlTags()} tried to report GM/spectator body (stale lobby corpse) — blocked", "ReportDeadBody");
            // 無言で弾くと「通報ボタンが効かない = バグ」と誤解されるので、遮断した理由を本人にだけ返す。
            __instance.Notify(GetString("StaleCorpseReportBlocked"));
            return false;
        }

        // CanReport/WaitReport はゲーム開始時に初期化されるため、開始前の一過性ウィンドウや
        // 途中参加者は null/未登録がありうる (NRE/KeyNotFound 源)。未登録は「通報可」として扱う。
        bool canReport = CanReport == null || CanReport.GetValueOrDefault(__instance.PlayerId, true);
        // 鬼の体を外した SetRole が落ち着くまでは会議を開かない (本編の客は SetRole の直後の会議で画面が壊れる)
        if (canReport && SeekerBody.HoldReport()) canReport = false;
        if (canReport && AirshipSpawnHold.IsHolding) canReport = false;
        if (!canReport || __instance.IsRoleBlocked())
        {
            if (!WaitReport.TryGetValue(__instance.PlayerId, out List<NetworkedPlayerInfo> waitList))
                WaitReport[__instance.PlayerId] = waitList = [];
            waitList.Add(target);
            Logger.Warn($"{__instance.GetNameWithRole().RemoveHtmlTags()}: Reporting is currently prohibited, so we will wait until it becomes possible.", "ReportDeadBody");
            return false;
        }

        Logger.Info($"{__instance.GetNameWithRole().RemoveHtmlTags()} => {target?.Object?.GetNameWithRole() ?? "null"}", "ReportDeadBody");

        try
        {
            foreach (KeyValuePair<byte, PlayerState> kvp in Main.PlayerStates)
                kvp.Value.LastRoom = GetPlayerById(kvp.Key)?.GetPlainShipRoom();
        }
        catch (Exception e) { ThrowException(e); }

        if (!AmongUsClient.Instance.AmHost) return true;

        try
        {
            // If the caller is dead, this process will cancel the meeting, so stop here.
            if (__instance.Data.IsDead || !__instance.IsAlive()) return false;

            //=============================================
            // Next, check whether this meeting is allowed
            //=============================================

            if (!target)
            {
                // PortalButton が本物のボタンを持ち上げたあとは、その試合中ずっと元の場所では押せない。
                // オプション側 (EmergencyCooldown 3600) は表示の担保にしかならない (ラウンド途中の変更が
                // 非モッド客の表示へ即反映されるかは未検証) ので、遮断の実体はここが持つ。
                // target 有りの通報 (死体通報) と Mayor の携帯ボタンには一切影響しない。
                if (PortalButton.RealButtonDisabled)
                {
                    Notify("PortalButton.ButtonMoved");
                    return false;
                }

                // fail-closed: 辞書未登録でも 0 とみなして必ず上限チェック＆加算する (旧 TryGetValue ガードだと
                // 未登録プレイヤーがチェックも加算もされず、緊急会議を無限に撃てる穴になっていた)。
                int used = Main.NumEmergencyMeetingsUsed.GetValueOrDefault(__instance.PlayerId);
                if (used >= Main.RealOptionsData.GetInt(Int32OptionNames.NumEmergencyMeetings))
                {
                    Notify("NoMoreEmergencyMeetingsLeft");
                    return false;
                }

                Main.NumEmergencyMeetingsUsed[__instance.PlayerId] = used + 1;
            }

            PlayerControl killer = target?.Object?.GetRealKiller();
            CustomRoles? killerRole = killer?.GetCustomRole();

            if (Main.PlayerStates.Values.Any(x => x.Role is Tremor { IsDoom: true })) return false;

            if (!target)
            {
                if (IsAnySabotageActive())
                {
                    Notify("CannotCallEmergencyMeetingWhileSabotage");
                    return false;
                }

                if (EvilBlender.On && EvilBlender.UseingId != byte.MaxValue)
                {
                    Notify("EvilBlenderMiniSabActive");
                    return false;
                }

                if (__instance.Is(CustomRoles.Jester) && !Jester.JesterCanUseButton.GetBool())
                {
                    Notify("JesterCannotCallEmergencyMeeting");
                    return false;
                }

                if (__instance.Is(CustomRoles.NonReport) && NonReport.BlocksButton)
                {
                    Notify("NonReportCannotUseButton");
                    return false;
                }

                if (__instance.Is(CustomRoles.Swapper) && !Swapper.CanStartMeeting.GetBool())
                {
                    Notify("SwapperCannotCallEmergencyMeeting");
                    return false;
                }

                if (__instance.Is(CustomRoles.Adrenaline) && !Adrenaline.CanCallMeeting(__instance))
                {
                    Notify("AdrenalineCannotCallEmergencyMeeting");
                    return false;
                }

                if (SoulHunter.IsSoulHunterTarget(__instance.PlayerId))
                {
                    Notify("SoulHunterTargetNotifyNoMeeting");
                    return false;
                }

                if (!Wyrd.CheckPlayerAction(__instance, Wyrd.Action.Button)) return false; // Player dies, no notify needed
            }

            if (target)
            {
                bool skinwalkerCanWear = __instance.Is(CustomRoles.Skinwalker)
                                         && __instance.GetAbilityUseLimit() >= 1
                                         && !Skinwalker.WornCorpseTargetId.ContainsKey(__instance.PlayerId);

                if ((Coroner.UnreportablePlayers.Contains(target.PlayerId) && !skinwalkerCanWear)
                    || Vulture.UnreportablePlayers.Contains(target.PlayerId)
                    || (killer && killer.Is(CustomRoles.Goddess))
                    || Main.PlayerStates[target.PlayerId].deathReason == PlayerState.DeathReason.Gambled
                    || killerRole == CustomRoles.Scavenger
                    || Cleaner.CleanerBodies.Contains(target.PlayerId)
                    || EndKnot.Modules.Ekm.EkrManager.IsCorpseUnreportable(target.PlayerId) // EKR passives.corpse="noReport"
                    || Skinwalker.WornCorpseTargetId.ContainsValue(target.PlayerId))
                {
                    Notify("UnreportableBody");
                    return false;
                }


                if (!Occultist.OnAnyoneReportDeadBody(target) ||
                    !Altruist.OnAnyoneCheckReportDeadBody(__instance, target) ||
                    !TimeMaster.OnAnyoneCheckReportDeadBody(__instance, target))
                {
                    Notify("PlayerWasRevived");
                    return false;
                }

                if (!Quarry.OnAnyoneCheckReportDeadBody(__instance))
                {
                    Notify("QuarryTarget");
                    return false;
                }

                if (!Librarian.OnAnyoneReport(__instance)) return false; // Player dies, no notify needed
                if (!Trapster.OnAnyoneCheckReportDeadBody(__instance, target)) return false; // Player dies, no notify needed
                if (!EndKnot.Modules.Audience.AudienceInterventions.OnAnyoneCheckReportDeadBody(__instance, target)) return false; // Fake body prank - report canceled, reporter notified inside

                if (!Hypnotist.OnAnyoneReport())
                {
                    if (__instance.AmOwner)
                        Achievements.Type.Hypnosis.CompleteAfterGameEnd();

                    Notify("HypnosisNoMeeting");
                    return false;
                }

                if (!Summoner.OnAnyoneReport())
                {
                    Notify("SummonedPlayerAlive");
                    return false;
                }

                if (!Wyrd.CheckPlayerAction(__instance, Wyrd.Action.Report)) return false; // Player dies, no notify needed

                PlayerControl tpc = target.Object;
                
                PlagueBearer.CheckAndSpreadInfection(__instance, tpc);
                PlagueBearer.CheckAndSpreadInfection(tpc, __instance);

                if (!Main.PlayerStates[__instance.PlayerId].Role.CheckReportDeadBody(__instance, target, killer)) return false;

                if (__instance.Is(CustomRoles.Unlucky) && (!tpc || !tpc.Is(CustomRoles.Bait)))
                {
                    if (IRandom.Instance.Next(0, 100) < Options.UnluckyReportSuicideChance.GetInt())
                    {
                        __instance.Suicide();
                        return false;
                    }
                }

                if (tpc.Is(CustomRoles.Disregarded))
                {
                    Notify("TargetDisregarded");
                    return false;
                }

                if (__instance.Is(CustomRoles.NonReport) && NonReport.BlocksReport)
                {
                    Notify("NonReportCannotReport");
                    return false;
                }            }

            if (Options.SyncButtonMode.GetBool() && !target)
            {
                Logger.Info($"Max buttons: {Options.SyncedButtonCount.GetInt()}, used: {Options.UsedButtonCount}", "ReportDeadBody");

                if (Options.SyncedButtonCount.GetFloat() <= Options.UsedButtonCount)
                {
                    Logger.Info("The ship has no more emergency meetings left", "ReportDeadBody");
                    Notify("ShipHasNoMoreMeetingsLeft");
                    return false;
                }

                Options.UsedButtonCount++;

                if (Math.Abs(Options.SyncedButtonCount.GetFloat() - Options.UsedButtonCount) < 0.5f)
                    Logger.Info("This was the last allowed emergency meeting", "ReportDeadBody");
            }
        }
        catch (Exception e) { ThrowException(e); }

        AfterReportTasks(__instance, target);

        // TOHK パリティのワイヤ方式 (ホスト先行入室+RPC遅延直送) はキック疑いにより
        // 既定無効 — enable_meeting_wire.txt を置いたときだけ通る (詳細は Modules/MeetingStartWire.cs)。
        // 既定は vanilla 続行 (AssignSelf/OpenMeetingRoom/RpcStartMeeting を vanilla が実行する従来経路)
        if (MeetingStartWire.WireEnabled)
        {
            MeetingRoomManager.Instance.AssignSelf(__instance, target);
            HudManager.Instance.OpenMeetingRoom(__instance);
            __instance.StartMeeting(target);
            MeetingStartWire.SendStartMeeting(__instance, target);

            return false;
        }

        return true;

        void Notify(string str) => __instance.Notify(ColorString(Color.yellow, GetString("CheckReportFail") + GetString(str)), 15f);
    }

    // synthetic: 「他役職・コマンドが起こした偽装通報」か。
    // 通常の通報 (CmdReportDeadBody → Prefix → ここ) は false、NoCheckStartMeeting 経由は既定 true。
    // 「自分が死体を見つけて通報したとき」の意味論を持つ処理 (EKR の on_report / Newscaster の調査対象)
    // だけがこのフラグを見る — 会議そのものの進行は従来どおり synthetic でも同一に走る。
    public static void AfterReportTasks(PlayerControl player, NetworkedPlayerInfo target, bool synthetic = false)
    {
        //=============================================================================================
        //    Hereinafter, it is confirmed that the meeting is allowed, and the meeting will start.
        //=============================================================================================

        // 入口で必ず1行出す。下の早期 return は関数ごと降りるので、これが無いと
        // 「この会議で EHR 側の会議処理が走ったか」をログから確かめる手段が無くなる。
        // 呼び出し口は2つ: 通報/緊急ボタン (Prefix の末尾 · 直前に通報ログが出る) と
        // NoCheckStartMeeting (通報ログを出さない)。
        // ⚠️ synthetic は呼び出し口の判別には使えない — Bait の自己通報が
        // NoCheckStartMeeting へ synthetic:false を渡すため、false でも通報経路とは限らない。
        Logger.Info($"AfterReportTasks entered (MeetingStarted={MeetingStarted}, synthetic={synthetic}, by={player?.Data?.PlayerName ?? "?"})", "ReportDeadBody");

        // 冪等ガード。ここに2本目として届くのは NoCheckStartMeeting 経由だけで、通報経路は
        // Prefix 冒頭の同じ条件で先に弾かれる。2本目が落ちても1本目が既に完走して会議を開いている。
        if (MeetingStarted) return;
        MeetingStarted = true;
        LateTask.New(() => MeetingStarted = false, 1f, "ResetMeetingStarted");

        try { EndKnot.Modules.Companion.CompanionEventEmitter.OnMeetingCalled(player, target); } catch { } // AI実況相棒アプリ向けイベント (OFF 時は即 return)

        ReportReasonNotice.OnReportConfirmed(player, target);
        MeetingHeader.OnReportConfirmed(player, target, synthetic);

        if (ClientControlGUI.HudHidden)
        {
            ClientControlGUI.HudHidden = false;
            if (HudManager.InstanceExists)
                HudManager.Instance.gameObject.SetActive(true);
        }

        if (!SubmergedCompatibility.IsSubmerged())
        {
            try
            {
                Main.PlayerStates.Values.DoIf(x => !x.IsDead, x => x.IsBlackOut = true);
                Main.EnumerateAlivePlayerControls().Do(x => x.SyncSettings());
            }
            catch (Exception e) { ThrowException(e); }
        }
        
        LateTask.New(() =>
        {
            Main.PlayerStates.Values.Do(x => x.IsBlackOut = false);
            MarkEveryoneDirtySettings();
        }, 3f, "RemoveBlackout");
        
        if (Main.GameTimer.IsRunning && !Options.GameTimeLimitRunsDuringMeetings.GetBool())
            Main.GameTimer.Stop();

        var allCNO = CustomNetObject.AllObjects.ToArray();

        // CNO Shapeshift reset loop removed: AU 2026 anti-cheat kicks host as "Hacking"
        // when sending Shapeshift RPC for a non-Shapeshifter NetId (CNO PlayerControl).
        // The LateTask below despawns CNOs, which fully cleans up their visual state.

        LateTask.New(() =>
        {
            foreach (CustomNetObject cno in allCNO)
            {
                try
                {
                    cno?.OnMeeting();
                }
                catch (Exception e) { ThrowException(e); }
            }
        }, 5f, "CNO OnMeeting");

        if (HudManager.InstanceExists) HudManager.Instance.SetRolePanelOpen(false);

        Asthmatic.RunChecks = false;

        Damocles.CountRepairSabotage = false;
        Stressed.CountRepairSabotage = false;

        Listener.LocalPlayerHeardMessagesThisMeeting = 0;

        GameEndChecker.ShouldNotCheck = false;

        try
        {
            if (Options.CurrentGameMode == CustomGameMode.Standard)
            {
                foreach (byte id in Main.DiedThisRound)
                {
                    PlayerControl receiver = id.GetPlayer();
                    if (!receiver) continue;

                    PlayerControl killer = receiver.GetRealKiller();
                    if (!killer) continue;

                    LateTask.New(() => SendMessage("\n", receiver.PlayerId, string.Format(GetString("DeathCommand"), killer.PlayerId.ColoredPlayerName(), (killer.Is(CustomRoles.Bloodlust) ? $"{CustomRoles.Bloodlust.ToColoredString()} " : string.Empty) + killer.GetCustomRole().ToColoredString()), importance: MessageImportance.Low), 13f);
                }
            }
        }
        catch (Exception e) { ThrowException(e); }

        Main.DiedThisRound = [];

        try { Main.EnumerateAlivePlayerControls().DoIf(x => x.Is(CustomRoles.Lazy), x => Lazy.BeforeMeetingPositions[x.PlayerId] = x.Pos()); }
        catch (Exception e) { ThrowException(e); }

        try { if (Lovers.PrivateChat.GetBool() && Main.LoversPlayers.Exists(x => x && x.IsAlive())) LateTask.New(() => ChatManager.ClearChat(Main.EnumerateAlivePlayerControls().ExceptBy(Main.LoversPlayers.ConvertAll(x => x.PlayerId), x => x.PlayerId).ToArray()), GameStates.CurrentServerType == GameStates.ServerType.Vanilla && !PlayerControl.LocalPlayer.IsAlive() ? 1.5f : 0f); }
        catch (Exception e) { ThrowException(e); }

        CustomSabotage.Reset();

        try
        {
            if (!target)
            {
                switch (Main.PlayerStates[player.PlayerId].Role)
                {
                    case Mayor:
                        Mayor.MayorUsedButtonCount[player.PlayerId]++;
                        break;
                    case Rogue rg:
                        rg.OnButtonPressed();
                        break;
                }

                if (QuizMaster.On)
                {
                    QuizMaster.Data.LastPlayerPressedButtonName = player.GetRealName();
                    QuizMaster.Data.NumEmergencyMeetings++;
                }
            }
            else
            {
                PlayerControl tpc = target.Object;

                if (tpc && !tpc.IsAlive())
                {
                    if (player.Is(CustomRoles.Forensic) && player.PlayerId != target.PlayerId)
                        Forensic.OnReportDeadBody(player, tpc);

                    if (player.Is(CustomRoles.MassMedia) && Main.PlayerStates[player.PlayerId].Role is MassMedia massMediaRole)
                        massMediaRole.OnSelfReport(target.PlayerId);
                }

                if (Virus.InfectedBodies.Contains(target.PlayerId))
                    Virus.OnKilledBodyReport(player);

                if (QuizMaster.On)
                {
                    QuizMaster.Data.LastReporterName = player.GetRealName();
                    QuizMaster.Data.LastReportedPlayer = (Palette.GetColorName(target.DefaultOutfit.ColorId), tpc);
                    if (MeetingStates.FirstMeeting) QuizMaster.Data.FirstReportedBodyPlayerName = tpc.GetRealName();
                }
            
                if (player.Is(CustomRoles.Looter))
                    tpc.GetCustomSubRoles().FindAll(x => !player.Is(x) && !x.IsGhostRole() && !x.IsNotAssignableMidGame() && CustomRolesHelper.CheckAddonConflict(x, player)).ForEach(x => player.RpcSetCustomRole(x));

                if (player.Is(CustomRoles.Absorber))
                {
                    float uses = tpc.GetAbilityUseLimit();

                    if (!float.IsNaN(uses) && uses > 0f)
                    {
                        if (uses < 1f)
                        {
                            player.RpcIncreaseAbilityUseLimitBy(uses);
                            tpc.SetAbilityUseLimit(0f);
                        }
                        else
                        {
                            player.RpcIncreaseAbilityUseLimitBy(1f);
                            tpc.RpcRemoveAbilityUse();
                        }
                    }
                }
            }

            if (QuizMaster.On)
            {
                if (MeetingStates.FirstMeeting) QuizMaster.Data.NumPlayersDeadFirstRound = Main.EnumeratePlayerControls().Count(x => !x.IsAlive() && !x.Is(CustomRoles.GM));
                QuizMaster.Data.NumMeetings++;
            }

            foreach (PlayerControl aliveLover in Main.LoversPlayers.FindAll(x => x && x.IsAlive() && Lovers.IsPairDead(x.PlayerId)))
            {
                if (Lovers.LoverDieConsequence.GetValue() != 1) break;

                switch (Lovers.LoverSuicideTime.GetValue())
                {
                    case 1:
                        aliveLover.Suicide(PlayerState.DeathReason.FollowingSuicide);
                        break;
                    case 2:
                        CheckForEndVotingPatch.TryAddAfterMeetingDeathPlayers(PlayerState.DeathReason.FollowingSuicide, aliveLover.PlayerId);
                        break;
                }
            }
        }
        catch (Exception e) { ThrowException(e); }

        foreach (PlayerControl pc in Main.EnumeratePlayerControls())
        {
            try
            {
                if (Main.CheckShapeshift.ContainsKey(pc.PlayerId) && !Doppelganger.DoppelVictim.ContainsKey(pc.PlayerId) && !Autoscopy.OriginalNames.ContainsKey(pc.PlayerId))
                    Camouflage.RpcSetSkin(pc, revertToDefault: true);

                if (Main.CurrentMap == MapNames.Fungle && (pc.IsMushroomMixupActive() || IsActive(SystemTypes.MushroomMixupSabotage)))
                    pc.FixMixedUpOutfit();
            
                if (Main.Invisible.Contains(pc.PlayerId))
                    LateTask.New(() => pc.RpcMakeVisible(), 1f, log: false);

                // Fix name when LateTask "Shapeshift Patch - Force Name" was not revert name back before meeting started
                if (pc.IsShifted() && Main.ShapeshiftIsAnimated.GetValueOrDefault(pc.PlayerId))
                {
                    Logger.Info($"Revert name back for shifted player: {player.GetNameWithRole().RemoveHtmlTags()}", "ReportDeadBody");
                    pc.RpcSetName(Main.AllPlayerNames[pc.PlayerId]);
                }

                // PhantomRolePatch.OnReportDeadBody(pc);
            }
            catch (Exception e) { ThrowException(e); }
        }

        EAC.TimeSinceLastTaskCompletion.Clear();

        try
        {
            Enigma.OnReportDeadBody(player, target);
            Medium.OnReportDeadBody(target);
            Mortician.OnReportDeadBody(player, target);
            Spiritualist.OnReportDeadBody(target);
            // Wave 3 契約 §2: Newscaster の既存防御は「target==null か」だけなので、target 付きの合成通報
            // (InSender / Anonymous / /mt <id>) に誤爆して「誰かが死体を見つけた」ことにしてしまっていた
            // EKR の on_report と同じ synthetic ゲートに乗せて同時に解消する。
            Newscaster.OnAnyoneReportDeadBody(player, target, synthetic);

            Bloodmoon.OnMeetingStart();
            Deadlined.OnMeetingStart();
            Commited.OnMeetingStart();
            Reroll.OnMeetingStart();

            // EKR logic: on_meeting_start は「走行中 fiber を全キャンセル」した
            // 直後に発火する。on_report はそのキャンセルより後ろに置く必要がある — 先に置くと、この2行の
            // 間で発火した fiber ごとキャンセルされて無言で死ぬ。
            EkrManager.FireMeetingStart();
            // Wave 3 契約 §2: on_report は「自分が死体を見つけて通報したとき」— 合成通報では発火しない。
            // (Bait の自己通報だけは synthetic:false で来る = 本物扱い。キラーは実際に死体に関与しており、
            //  ReportBaitAtAllCost という無関係なホストオプションで発火有無が変わる非対称を作らないため)
            if (target && !synthetic) EkrManager.FireReport(player, target.Object);
        }
        catch (Exception e) { ThrowException(e); }

        Main.LastVotedPlayerInfo = null;
        Arsonist.ArsonistTimer.Clear();
        Investigator.InvestigatorTimer.Clear();
        Puppeteer.PuppeteerList.Clear();
        Puppeteer.PuppeteerDelayList.Clear();
        Veteran.VeteranInProtect.Clear();
        Grenadier.GrenadierBlinding.Clear();
        SecurityGuard.BlockSabo.Clear();
        Grenadier.MadGrenadierBlinding.Clear();
        FortuneTeller.DidVote.Clear();
        Oracle.DidVote.Clear();

        Imitator.ImitatingRole.ToArray().DoIf(x => !Main.PlayerStates.TryGetValue(x.Key, out var s) || s.MainRole != x.Value, x => Imitator.ImitatingRole.Remove(x.Key));
        Imitator.ImitatingRole.SetAllValues(CustomRoles.Imitator);

        ShrineMaiden.CurrentReportTarget = target;

        // 呪いは各役職の OnReportDeadBody (告知を組む) より先に付ける
        if (target && !synthetic)
        {
            try { NecroJackal.OnAnyoneReport(player, target); }
            catch (Exception e) { ThrowException(e); }
        }

        foreach (PlayerState state in Main.PlayerStates.Values)
        {
            try
            {
                if (state.Role.IsEnable)
                    state.Role.OnReportDeadBody();
            }
            catch (Exception e) { ThrowException(e); }
        }

        Main.AbilityCD.Clear();
        SendRPC(CustomRPC.SyncAbilityCD, 2);

        try
        {
            if (player.Is(CustomRoles.Damocles)) Damocles.OnReport(player.PlayerId);

            Damocles.OnMeetingStart();

            if (CustomRoles.Shibboleth.RoleExist()) Shibboleth.OnMeetingStart();

            if (player.Is(CustomRoles.Stressed)) Stressed.OnReport(player);

            Stressed.OnMeetingStart();

        }
        catch (Exception e) { ThrowException(e); }

        // 転向した猫の役職インスタンスは差し替わって消えるので、キルバックの保険は
        // 役職インスタンスの OnReportDeadBody ではなくここから呼ぶ。
        // ⚠️ 上の try とは分けること — 同じ try に入れると Damocles/Shibboleth/Stressed のどれかが
        // 例外を投げた回だけ保険が無音で飛ぶ (キラーが会議を挟んで生き延びる)。
        try
        {
            SchrodingersCat.OnAnyoneReportDeadBody();
        }
        catch (Exception e) { ThrowException(e); }

        MeetingTimeManager.OnReportDeadBody();

        NameNotifyManager.Reset();
        NotifyRoles(true, ForceLoop: true, CamouflageIsForMeeting: true, GuesserIsForMeeting: true);

        try
        {
            Main.ProcessShapeshifts = false;

            void Action()
            {
                foreach (PlayerControl pc in Main.EnumeratePlayerControls())
                {
                    try
                    {
                        if (pc.IsAlive())
                        {
                            if (Camouflage.IsCamouflage && !Magistrate.CallCourtNextMeeting && !Doppelganger.DoppelVictim.ContainsKey(pc.PlayerId) && !Autoscopy.OriginalNames.ContainsKey(pc.PlayerId))
                                Camouflage.RpcSetSkin(pc, revertToDefault: true, forceRevert: true);

                            if (Magistrate.CallCourtNextMeeting)
                            {
                                string name = pc.GetRealName();
                                RpcChangeSkin(pc, new NetworkedPlayerInfo.PlayerOutfit().Set(name, 15, "", "", "", "", ""));
                            }

                            if (Main.CheckShapeshift.ContainsKey(pc.PlayerId))
                                pc.RpcShapeshift(pc, false);

                            if (pc.Is(CustomRoles.Truant))
                                Main.AllPlayerSpeed[pc.PlayerId] = Main.MinSpeed;
                        }
                        else if (!pc.Data.IsDead && (!pc.AmOwner || !TempReviveHostRunning))
                            pc.RpcExileV2();
                    }
                    catch (Exception e) { ThrowException(e); }
                }
            }

            if (!Camouflage.IsCamouflage && !Magistrate.CallCourtNextMeeting) Action();
            else CombineSendTimeLowering(Action);

            RPCHandlerPatch.RemoveExpiredWhiteList();

            Camouflage.CamoTimesThisRound = 0;

            NumSnapToCallsThisRound = 0;

            if (HudManagerPatch.AchievementUnlockedText == string.Empty)
                HudManagerPatch.ClearLowerInfoText();

            Logger.Info("AfterReportTasks finished", "ReportDeadBody");
        }
        catch (Exception e) { ThrowException(e); }
    }
}

//[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.FixedUpdate))]
internal static class FixedUpdatePatch
{
    private static readonly StringBuilder Mark = new(20);
    private static readonly StringBuilder Suffix = new();
    private static int LevelKickBufferTime = 10;

    // FriendCode 未着による level-kick 誤爆を防ぐ join 後の猶予 (秒)。不正色キック側と同じ値。
    private const float FriendCodeKickGraceSeconds = 10f;

    private static readonly Dictionary<byte, int> DeadBufferTime = [];
    private static readonly Dictionary<byte, long> LastUpdate = [];
    private static readonly Dictionary<byte, long> LastAddAbilityTime = [];

    // 直近に RpcSetName でブロードキャストした装飾名を PlayerId ごとにキャッシュ。
    // 名前が変わっていない限り再送しない(dirty check)。ApplySuffix はホスト/タグ持ちに対し
    // 毎 tick 必ず名前を返すため、これが無いと同一名を ~1.67 回/秒 × クライアント数で Reliable 再送し、
    // 上り帯域を食い潰して公式サーバーの ping timeout 切断を誘発する。
    // 新規参加者が装飾名を取り損ねないよう、参加時に OnPlayerJoinedPatch がこれをクリアする。
    public static readonly Dictionary<byte, string> LastBroadcastName = [];

    // 計器(AC 送信ゼロ・純カウンタ)。dirty-check が実際に flood を止めているかを HealthLog の HB に
    // 毎秒デルタで載せて可視化する。RpcSetName は vanilla raw writer で DCTX リングに写らないため、
    // 修正の効き目を確認できる唯一の直接証拠になる。修正効き=NameSkip だけ伸びて NameSent はほぼ 0。
    public static long NameSent;
    public static long NameSkip;

    // AmongUsClient.AmHost は interop の getter 呼び (runtime_invoke + bool の box) で、毎 tick × 全員 × 数回の呼びが
    // il2cpp 側のゴミになる (2026-09-07 第36弾: pc.head 200B/呼 ≈ bool 呼び 4 本)。tick 内で変わらない値なので
    // FixedUpdateCaller が tick 冒頭に 1 回だけ読んで、この経路はそれを参照する。
    internal static bool AmHostTick;

    private static long LastErrorTS;
    private static long LastSelfNameUpdateTS;

    public static void Postfix(PlayerControl __instance, bool lowLoad)
    {
        // pc.head = DoPostfix より前 (kill 猶予 / CNO / 通報待ち / 幽霊役職 / 死者間引き) の帰属。pcloop の子。
        var headCur = Modules.AllocProbe.Now();
        // 2026-09-07 第37弾: IsInTask (= MeetingHud.Instance の op_Implicit) と ExileController.Instance (op_Implicit) は
        // 1 本 ≈32B の il2cpp 確保。この 1 人分の処理で 7 回 / 4 回読んでいたのを 1 回に畳み、DoPostfix と各モジュールへ渡す。
        // tick 単位 (全員共通) のキャッシュにしないのは、下の通報処理でループ中に MeetingHud が生成されて反転しうるため。
        // try の外で読む: 中で例外が出ても DoPostfix には実値が渡る (false 固定で渡すと Spurt 復元等のゲートが反転する)。
        bool inTask = GameStates.IsInTask;
        bool exile = ExileController.Instance;

        try
        {
            if (__instance.PlayerId >= 200) return;

            CheckMurderPatch.Update(__instance.PlayerId);

            byte id = __instance.PlayerId;
            // AmOwner (il2cpp getter) を PlayerId 比較 (field 読み) に置換 — DoPostfix の self と同じ判定式
            bool self = id == PlayerControl.LocalPlayer.PlayerId;

            // CNO の毎 tick 送信は 1 tick に 1 回だけ発火させる必要があるので、PlayerId 比較で絞った上で AmOwner でも確認する
            // (AllPlayerControls に PlayerId 未確定のエントリが同居した場合の二重発火を防ぐ。getter を払うのはホスト自身の 1 体分だけ)
            if (AmHostTick && self && __instance.AmOwner)
            {
                CustomNetObject.FixedUpdate();
                CnoShapeshiftedOutfit.OnFixedUpdate();
            }

            if (AmHostTick && inTask && ReportDeadBodyPatch.CanReport != null && ReportDeadBodyPatch.CanReport.GetValueOrDefault(id, true) && !id.IsPlayerRoleBlocked() && !SeekerBody.HoldsReports && !AirshipSpawnHold.IsHolding && ReportDeadBodyPatch.WaitReport.TryGetValue(id, out List<NetworkedPlayerInfo> waitReports) && waitReports.Count > 0)
            {
                NetworkedPlayerInfo info = waitReports[0];
                waitReports.Clear();
                Logger.Info($"{__instance.GetNameWithRole().RemoveHtmlTags()}: Now that it is possible to report, we will process the report.", "ReportDeadBody");
                __instance.ReportDeadBody(info);
                inTask = GameStates.IsInTask; // 通報で会議が始まっていれば以降は会議中として扱う (従来と同じ読み直し)
            }

            if (AmHostTick)
            {
                if (GhostRolesManager.IsDeathGhostRoleDeferred(id))
                    GhostRolesManager.FlushDeferredDeathRole(__instance);

                if (GhostRolesManager.AssignedGhostRoles.TryGetValue(id, out (CustomRoles Role, IGhostRole Instance) ghostRole))
                {
                    switch (ghostRole.Instance)
                    {
                        case Haunter haunter:
                            haunter.Update(__instance);
                            break;
                        case Bloodmoon:
                            Bloodmoon.Update(__instance);
                            break;
                    }
                }
                else if (!Main.HasJustStarted && inTask && !exile && GhostRolesManager.ShouldHaveGhostRole(__instance))
                    GhostRolesManager.AssignGhostRole(__instance);
            }

            if (GameStates.InGame && Options.DontUpdateDeadPlayers.GetBool() && !(self && __instance.IsHost()) && !__instance.IsAlive() && !__instance.GetCustomRole().NeedsUpdateAfterDeath() && !__instance.HasAbilityCD() && Options.CurrentGameMode is not CustomGameMode.RoomRush and not CustomGameMode.Quiz)
            {
                int buffer = Options.DeepLowLoad.GetBool() ? 150 : 60;
                DeadBufferTime.TryAdd(id, buffer);
                DeadBufferTime[id]--;

                if (DeadBufferTime[id] > 0)
                {
                    Modules.AllocProbe.Mark("pc.head", headCur);
                    return;
                }

                DeadBufferTime[id] = buffer;
            }
        }
        catch (Exception e) { ThrowException(e); }

        Modules.AllocProbe.Mark("pc.head", headCur);

        try { DoPostfix(__instance, lowLoad, inTask, exile); }
        catch (Exception ex)
        {
            if (OnGameJoinedPatch.JoiningGame && ex is NullReferenceException) return;
            
            long now = TimeStamp;
            string nameWithRole = __instance.GetNameWithRole();
            if (string.IsNullOrWhiteSpace(nameWithRole)) return;

            if (LastErrorTS != now)
            {
                Logger.Error($"Error for {nameWithRole}:", "FixedUpdatePatch");
                ThrowException(ex);
                LastErrorTS = now;
                return;
            }

            Logger.Error($"Error for {nameWithRole}: {ex}", "FixedUpdatePatch");
        }
    }

    private static void DoPostfix(PlayerControl player, bool lowLoad, bool inTask, bool exile)
    {
        // 突然の切断では PlayerControl の破棄と Data の除去が数フレームずれるため、毎フレーム全プレイヤーを
        // 回るこの経路が「本体は生きているが Data が無い」中間状態を踏む。この関数に切断処理は無いので
        // 抜けても失うものはない。
        if (!Il2Direct.Alive(player)) return;
        NetworkedPlayerInfo playerData = player.Data; // Data の get は毎回 wrapper を作るので 1 回だけ
        if (!Il2Direct.Alive(playerData) || playerData.Disconnected) return;

        var alloc = Modules.AllocProbe.Now(); // pcloop 内の区間帰属 ("pc." 系統は tickKB へ二重計上されない)

        byte playerId = player.PlayerId;
        byte lpId = PlayerControl.LocalPlayer.PlayerId;
        bool self = playerId == lpId; // Updates that are independent of the player are only executed for the local player.

        bool alive = player.IsAlive();

        if (self)
        {
            CustomSabotage.UpdateAll();
            Zoom.OnFixedUpdate();
            StreamerCamera.OnFixedUpdate();

            if (!lowLoad)
            {
                NameNotifyManager.OnFixedUpdate();
                LastImpostor.SetSubRole();
                LastNeutral.SetSubRole();
            }
        }

        if (!lowLoad)
        {
            TargetArrow.OnFixedUpdate(player, inTask);
            LocateArrow.OnFixedUpdate(player, inTask);

            if (AmHostTick)
            {
                Camouflage.OnFixedUpdate(player, self);

                if (self && Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.FFA or CustomGameMode.CaptureTheFlag or CustomGameMode.NaturalDisasters or CustomGameMode.Snowdown && IntroCutsceneDestroyPatch.IntroDestroyTS + 20 == TimeStamp)
                    NotifyRoles();
            }
        }

        long now = TimeStamp;

        alloc = Modules.AllocProbe.Mark("pc.core.self", alloc);

        if (AmHostTick)
        {
            AFKDetector.OnFixedUpdate(player, inTask, exile);

            if (GameStates.IsLobby && ((ModUpdater.HasUpdate && ModUpdater.ForceUpdate) || ModUpdater.IsBroken || !Main.AllowPublicRoom) && AmongUsClient.Instance.IsGamePublic)
                AmongUsClient.Instance.ChangeGamePublic(false);

            // Kick low-level people
            if (!lowLoad && GameSettingMenuPatch.LastPresetChange + 5 < TimeStamp && GameStates.IsLobby && !player.AmOwner && Options.KickLowLevelPlayer.GetInt() != 0 && (
                (player.Data.PlayerLevel != 0 && player.Data.PlayerLevel < Options.KickLowLevelPlayer.GetInt()) ||
                // FriendCode も ColorId と同じく post-spawn に非同期で届く。LevelKickBufferTime はフレーム数
                // カウンタ (実質サブ秒) しかないため、低速回線 joiner の「データ未着」を誤爆しうる。
                // 不正色キックと同じ join 時刻ベースの猶予を掛ける。
                (player.Data.FriendCode == string.Empty && (!GameStartManagerPatch.ClientJoinTime.TryGetValue(player.OwnerId, out float fcJoinTime) || Time.time - fcJoinTime >= FriendCodeKickGraceSeconds))
            ))
            {
                LevelKickBufferTime--;

                if (LevelKickBufferTime <= 0)
                {
                    LevelKickBufferTime = 20;

                    ClientData lowLevelClient = player.GetClient();
                    if (lowLevelClient != null && lowLevelClient.ProductUserId != "")
                    {
                        string hashedPuid = lowLevelClient.GetHashedPuid();
                        BanManager.AddTempBan(hashedPuid);
                    }

                    if (!Main.EnumeratePlayerControls().All(x => x.Data.PlayerLevel <= 1))
                    {
                        string msg = string.Format(GetString("KickBecauseLowLevel"), player.GetRealName().RemoveHtmlTags());
                        Logger.SendInGame(msg, Color.yellow);
                        AmongUsClient.Instance.KickPlayer(player.OwnerId, true);
                        Logger.Info(msg, "Low Level Temp Ban");
                    }
                }
            }

            alloc = Modules.AllocProbe.Mark("pc.core.afk", alloc);

            if (!GameStates.IsLobby)
            {
                var roleStart = alloc; // pc.core.role は下のサブ区間 3 本の合計 (サブ計測を足しても総量の意味を変えない)
                // Is(addon) は毎回 `!player` (op_Implicit) を払う。この関数は入口で player の生存を確認済みなので、
                // PlayerStates を 1 回引いて SubRoles を直接見る (GetCustomSubRoles と同じ台帳・同じ結果)。
                List<CustomRoles> ownSubRoles = Main.PlayerStates.TryGetValue(playerId, out PlayerState ownState) ? ownState.SubRoles : null;
                bool hasHaste = ownSubRoles != null && ownSubRoles.Contains(CustomRoles.Haste);

                if (ownSubRoles != null && ownSubRoles.Contains(CustomRoles.Spurt) && !Mathf.Approximately(Main.AllPlayerSpeed[playerId], Spurt.StartingSpeed[playerId]) && !inTask && !GameStates.IsMeeting) // fix ludicrous bug
                {
                    Main.AllPlayerSpeed[playerId] = Spurt.StartingSpeed[playerId];
                    player.MarkDirtySettings();
                }

                if (!Main.KillTimers.TryAdd(playerId, 10f) && (!player.inVent || hasHaste) && Main.KillTimers[playerId] > 0)
                    Main.KillTimers[playerId] -= Time.fixedDeltaTime;

                if (self)
                {
                    if (QuizMaster.On && inTask && !lowLoad && QuizMaster.AllSabotages.FindFirst(IsActive, out SystemTypes active))
                        QuizMaster.Data.LastSabotage = active;
                }

                if (!lowLoad && hasHaste && player.IsModdedClient())
                    player.ForceKillTimerContinue = true;

                if (DoubleTrigger.FirstTriggerTimer.Count > 0)
                    DoubleTrigger.OnFixedUpdate(player);

                SabotageSystemTypeUpdateSystemPatch.SabotageDoubleTrigger.Update(Time.deltaTime);

                alloc = Modules.AllocProbe.Mark("pc.core.role.pre", alloc);

                if (Main.PlayerStates.TryGetValue(playerId, out PlayerState s) && s.Role.IsEnable)
                    s.Role.OnFixedUpdate(player);

                alloc = Modules.AllocProbe.Mark("pc.core.role.fx", alloc);

                if (inTask && player.Is(CustomRoles.PlagueBearer) && PlagueBearer.IsPlaguedAll(player))
                {
                    player.RpcSetCustomRole(CustomRoles.Pestilence);
                    player.Notify(GetString("PlagueBearerToPestilence"));
                    player.RpcGuardAndKill(player);
                    ExplosionFx.PlayFor(ExplosionFx.Kind.PestilenceRise, player.Pos(), 1f, player);

                    var state = Main.PlayerStates[playerId];
                    state.SubRoles
                        .FindAll(x => x is CustomRoles.Fragile or CustomRoles.Unbound or CustomRoles.Diseased or CustomRoles.Antidote or CustomRoles.Beartrap or CustomRoles.Youtuber or CustomRoles.Lucky or CustomRoles.Onbound or CustomRoles.Allergic or CustomRoles.Asthmatic or CustomRoles.Bewilder or CustomRoles.Compelled or CustomRoles.Unlucky or CustomRoles.Bait)
                        .ForEach(state.RemoveSubRole);

                    if (!PlagueBearer.PestilenceList.Contains(playerId))
                        PlagueBearer.PestilenceList.Add(playerId);

                    player.SetKillCooldown(5f);
                    PlagueBearer.PlayerIdList.Remove(playerId);
                }

                Modules.AllocProbe.Mark("pc.core.role.plague", alloc);
                alloc = Modules.AllocProbe.Mark("pc.core.role", roleStart);

                bool checkPos = inTask && !exile && !AntiBlackout.SkipTasks && alive && !Pelican.IsEaten(playerId) && Main.IntroDestroyed;
                if (checkPos)
                {
                    Asthmatic.OnCheckPlayerPosition(player);
                    Transfer.OnCheckPlayerPosition(player);
                }

                foreach (PlayerState state in Main.PlayerStates.Values)
                {
                    if (state.Role.IsEnable)
                    {
                        if (checkPos) state.Role.OnCheckPlayerPosition(player);
                        state.Role.OnGlobalFixedUpdate(player, lowLoad);
                    }
                }

                alloc = Modules.AllocProbe.Mark("pc.core.glob", alloc);

                if (Main.PlayerStates.TryGetValue(playerId, out PlayerState playerState) && inTask && alive)
                {
                    List<CustomRoles> subRoles = playerState.SubRoles;

                    if (!lowLoad)
                    {
                        if (subRoles.Contains(CustomRoles.Dynamo)) Dynamo.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Spurt)) Spurt.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Damocles)) Damocles.Update(player);
                        if (subRoles.Contains(CustomRoles.Stressed)) Stressed.Update(player);
                        if (subRoles.Contains(CustomRoles.Disco)) Disco.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Clumsy)) Clumsy.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Sonar)) Sonar.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Sleep)) Sleep.CheckGlowNearby(player);
                        if (subRoles.Contains(CustomRoles.Introvert)) Introvert.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Allergic)) Allergic.OnFixedUpdate(player);
                        if (subRoles.Contains(CustomRoles.Entombed)) Entombed.OnFixedUpdate(player);
                    }
                }
                
                if (inTask && alive && !lowLoad)
                    Asthmatic.OnFixedUpdate();

                alloc = Modules.AllocProbe.Mark("pc.core.sub", alloc);

                if (!lowLoad && Options.UsePets.GetBool() && inTask && (!LastUpdate.TryGetValue(playerId, out long lastPetNotify) || lastPetNotify < now))
                {
                    if (Main.AbilityCD.TryGetValue(playerId, out (long StartTimeStamp, int TotalCooldown) timer))
                    {
                        SendOption sendOption = SendOption.None;
                        
                        if (timer.StartTimeStamp + timer.TotalCooldown < now || (!alive && !player.HasGhostRole()))
                        {
                            player.RemoveAbilityCD();
                            sendOption = SendOption.Reliable;
                        }

                        long remaining = timer.TotalCooldown - (now - timer.StartTimeStamp);
                        
                        if (!player.IsModdedClient() && remaining <= 30)
                        {
                            if (remaining % 10 == 0 || remaining == 5) sendOption = SendOption.Reliable;
                            NotifyRoles(SpecifySeer: player, SpecifyTarget: player, SendOption: sendOption);
                        }

                        LastUpdate[playerId] = now;
                    }
                }

                alloc = Modules.AllocProbe.Mark("pc.core.pet", alloc);

                if (!lowLoad) Randomizer.OnFixedUpdateForPlayers(player);

                RoleBlockManager.OnFixedUpdate(player);
            }
        }

        alloc = Modules.AllocProbe.Mark("pc.core", alloc);

        if (!lowLoad)
        {
            // Ability Use Gain every 5 seconds
            if (inTask && alive && Main.PlayerStates.TryGetValue(playerId, out PlayerState state) && state.TaskState.IsTaskFinished && (!LastAddAbilityTime.TryGetValue(playerId, out long ts) || ts + 5 < now))
            {
                LastAddAbilityTime[playerId] = now;
                AddExtraAbilityUsesOnFinishedTasks(player);
            }

            if (AmHostTick && inTask && alive && Options.LadderDeath.GetBool())
                FallFromLadder.FixedUpdate(player);

            // 内側 (DisableDevice.FixedUpdate 冒頭) の早期 return と同じ顔ぶれを並べること。
            // ここが古いままだと、その役職が居てもデバイス無効化の設定が OFF の卓で関数ごと呼ばれない。
            if (inTask && self && AmHostTick && (Options.DisableDevices.GetBool() || DisableDevice.TimeLimitEnabled || CustomRoles.InfoPoor.IsEnable() || CustomRoles.MassMedia.IsEnable() || Rogue.On))
                DisableDevice.FixedUpdate();

            // IsShifted ガード: タグ持ち (dev/mod/vip) プレイヤーは ApplySuffix が変装中も生名を
            // 返し続けるため、RpcSetNameMirrorCachePatch のキャッシュ同期と組み合わさると
            // Shapeshift の変装名 (:1025 Force Name) を次 tick で本名に戻してしまう。
            // 変装中は再送を止め、変装名を保持する (ロビーでは誰も変装しないので影響なし)。
            // introQuiet: intro 中は全員がイントロ画面で名前が見えないため、装飾名 broadcast を
            // クライアントの intro 構築窓に着弾させない (暗転サーガ・T2残党退避 2026-07-31)。
            // FTM 退避時は初手会議明けまで延長。解除時の flush は、ApplySuffix が既定設定では
            // host/タグ持ち/DirtyName 登録者しか通さないため通常 0〜数件。FormatNameMode=1 (色名モード)
            // の部屋のみ全員分が解除フレームに載るが、PacketRateGate 経由なので kick には直結しない。
            bool introQuiet = GameStates.InGame && (!Main.IntroDestroyed || IntroCutsceneDestroyPatch.NameBroadcastHold);

            if (!introQuiet && !Main.DoBlockNameChange && !player.IsShifted() && ApplySuffix(player, out var name))
            {
                // 公式鯖の NameBudget クランプ (単発 SetName 超過キック対策)。必ず dirty-check の前に
                // 掛けること — クランプ前の値で比較するとミラー (=実送信名) と永遠に一致せず毎 tick 再送ループになる。
                name = CustomRpcSenderExtensions.ClampNameForOfficialServer(name, out _);

                if (!LastBroadcastName.TryGetValue(playerId, out var lastBroadcast) || lastBroadcast != name)
                {
                    LastBroadcastName[playerId] = name;
                    player.RpcSetName(name);
                    NameSent++;
                }
                else NameSkip++;
            }
        }

        alloc = Modules.AllocProbe.Mark("pc.abil", alloc);

        var nameStart = alloc; // pc.name は下のサブ区間 4 本の合計 (サブ計測を足しても総量の意味を変えない)

        if (GameStates.IsEnded || !Main.IntroDestroyed || GameStates.IsMeeting || Il2Direct.Alive(ExileController.Instance) || AntiBlackout.SkipTasks) return;

        bool shouldUpdateRegardlessOfLowLoad = self && GameStates.InGame && PlayerControl.LocalPlayer.IsAlive() && ((PlayerControl.AllPlayerControls.Count > 30 && LastSelfNameUpdateTS != now && Options.CurrentGameMode is CustomGameMode.StopAndGo or CustomGameMode.HotPotato or CustomGameMode.Speedrun or CustomGameMode.RoomRush or CustomGameMode.KingOfTheZones or CustomGameMode.Quiz or CustomGameMode.Mingle) || DirtyName.Remove(lpId));

        if (lowLoad && !shouldUpdateRegardlessOfLowLoad) return;

        if (self) LastSelfNameUpdateTS = now;

        if (GameStates.IsLobby && !player.AmOwner)
        {
            if (Main.PlayerVersion.TryGetValue(playerId, out PlayerVersion ver))
            {
                if (Main.ForkId != ver.forkId)
                    player.cosmetics.nameText.text = $"<color=#ff0000><size=1.4>{ver.forkId}</size>\n{player.name}</color>";
                else if (Main.Version.CompareTo(ver.version) == 0)
                    player.cosmetics.nameText.text = ver.tag == $"{ThisAssembly.Git.Commit}({ThisAssembly.Git.Branch})" ? Main.ShowModdedClientText.Value ? $"<color=#00a5ff><size=1.4>{GetString("ModdedClient")}</size>\n{player.name}</color>" : $"<color=#00a5ff>{player.name}</color>" : $"<color=#ffff00><size=1.4>{ver.tag}</size>\n{player.name}</color>";
                else
                    player.cosmetics.nameText.text = $"<color=#ff0000><size=1.4>v{ver.version}</size>\n{player.name}</color>";
            }
            else
            {
                ClientData client = player.GetClient();
                player.cosmetics.nameText.text = client != null && Main.ShowPlayerInfoInLobby.Value && !player.AmOwner ? $"<#888888><size=1.2>{client.PlatformData.Platform} | {player.FriendCode} | {client.GetHashedPuid()}</size></color>\n{player.Data?.PlayerName}" : player.Data?.PlayerName;
            }
        }

        if (GameStates.IsInGame)
        {
            if (!AmHostTick && Options.CurrentGameMode != CustomGameMode.Standard) return;

            bool shouldSeeTargetAddons = self || new[] { PlayerControl.LocalPlayer, player }.All(x => x.Is(Team.Impostor));


            string roleText;
            bool hideRoleText = false;

            if (Options.CurrentGameMode is not CustomGameMode.Standard and not CustomGameMode.HideAndSeek || !IsRoleTextEnabled(player))
            {
                roleText = string.Empty;
                hideRoleText = true;
            }
            else
            {
                (string, Color) roleTextData = GetRoleText(lpId, playerId, seeTargetBetrayalAddons: shouldSeeTargetAddons);
                roleText = ColorString(roleTextData.Item2, roleTextData.Item1);
            }

            if (!hideRoleText && PlayerControl.LocalPlayer.IsAlive() && PlayerControl.LocalPlayer.IsRevealedPlayer(player) && player.Is(CustomRoles.Trickster))
            {
                roleText = Investigator.RandomRole[lpId];
                roleText += Investigator.GetTaskState();
            }

            string progressText = GetProgressText(player);

            if (progressText.RemoveHtmlTags().Length > 25 && Main.VisibleTasksCount)
                progressText = $"\n{progressText}";

            bool stopandgo = Options.CurrentGameMode == CustomGameMode.StopAndGo;

            if (!hideRoleText && Main.VisibleTasksCount)
            {
                if (stopandgo) roleText = roleText.Insert(0, progressText);
                else roleText += progressText;
            }

            alloc = Modules.AllocProbe.Mark("pc.name.role", alloc);

            PlayerControl seer = PlayerControl.LocalPlayer;
            PlayerControl target = player;

            if (target.Is(CustomRoles.Car))
            {
                target.cosmetics.nameText.text = Car.Name;
                return;
            }

            if (Main.PlayerStates.TryGetValue(target.PlayerId, out var targetState) && targetState.Role is Tree { TreeSpriteActive: true })
            {
                target.cosmetics.nameText.text = Tree.Sprite;
                return;
            }

            Mark.Clear();
            Suffix.Clear();

            string realName = target.GetRealName();
            
            if (ApplySuffix(player, out var formattedName))
                realName = formattedName;

            if (target.Is(CustomRoles.BananaMan))
                realName = realName.Insert(0, $"{GetString("Prefix.BananaMan")} ");

            if (!self && Main.PlayerStates.TryGetValue(target.PlayerId, out var tState) && tState.Role is Venerer { ChangedSkin: true })
                realName = string.Empty;

            if (self && inTask) // target == player なので AmOwner と同値 (il2cpp getter を払わない)
            {
                if (target.Is(CustomRoles.Arsonist) && target.IsDouseDone())
                    realName = ColorString(GetRoleColor(CustomRoles.Arsonist), GetString(Options.UsePets.GetBool() ? "PetToWin" : "EnterVentToWin"));
                else if (target.Is(CustomRoles.Revolutionist) && target.IsDrawDone()) realName = ColorString(GetRoleColor(CustomRoles.Revolutionist), string.Format(GetString("EnterVentWinCountDown"), Revolutionist.RevolutionistCountdown.GetValueOrDefault(lpId, 10)));

                if (Pelican.IsEaten(lpId)) realName = ColorString(GetRoleColor(CustomRoles.Pelican), GetString("EatenByPelican"));

                switch (Options.CurrentGameMode)
                {
                    case CustomGameMode.SoloPVP:
                        SoloPVP.GetNameNotify(target, ref realName);
                        break;
                    case CustomGameMode.BedWars when self:
                    case CustomGameMode.Quiz when self:
                        realName = string.Empty;
                        break;
                }

                if (Deathpact.IsInActiveDeathpact(seer)) realName = Deathpact.GetDeathpactString(seer);

                if (Options.CurrentGameMode != CustomGameMode.BedWars && NameNotifyManager.GetNameNotify(target, out string name) && name.Length > 0)
                    realName = name;
            }

            // Name Color Manager
            realName = realName.ApplyNameColorData(seer, target, false);

            alloc = Modules.AllocProbe.Mark("pc.name.real", alloc);

            Suffix.Append(BuildSuffix(seer, target, meeting: GameStates.IsMeeting));

            alloc = Modules.AllocProbe.Mark("pc.name.bsuf", alloc);

            List<string> additionalSuffixes = [];

            if (self) additionalSuffixes.Add(CustomTeamManager.GetSuffix(seer));

            additionalSuffixes.Add(AFKDetector.GetSuffix(seer, target));
            
            // 仲間側の分岐は「透明」表示自体が相手をインポスターだと明かすので、一匹狼は名前色と同じく除外する
            // (この行は役職テキストのゲートを通らず単独で積まれるため、他所を塞いでもここだけ残る)。
            if (!GameStates.IsMeeting && Options.CurrentGameMode == CustomGameMode.Standard && Main.Invisible.Contains(target.PlayerId) && ((self && seer.IsAlive() && target.GetCustomRole() is not (CustomRoles.Swooper or CustomRoles.Wraith or CustomRoles.Chameleon)) || (seer.IsImpostor() && target.IsImpostor() && !seer.Is(CustomRoles.OneWolf) && !target.Is(CustomRoles.OneWolf))) && !Modules.Ekm.EkrManager.CanSeeInvisible(seer, target))
                additionalSuffixes.Add(ColorString(Palette.White_75Alpha, "\n" + GetString("Invisible")));

            switch (target.GetCustomRole())
            {
                case CustomRoles.Snitch when seer.IsImpostor() && target.Is(CustomRoles.Madmate) && target.GetTaskState().IsTaskFinished:
                    Mark.Append(ColorString(GetRoleColor(CustomRoles.Impostor), "★"));
                    break;
                case CustomRoles.Marshall when Marshall.CanSeeMarshall(seer) && target.GetTaskState().IsTaskFinished:
                    Mark.Append(ColorString(GetRoleColor(CustomRoles.Marshall), "★"));
                    break;
                case CustomRoles.SuperStar when Options.EveryOneKnowSuperStar.GetBool():
                    Mark.Append(ColorString(GetRoleColor(CustomRoles.SuperStar), "★"));
                    break;
                case CustomRoles.Infection:
                    Mark.Append(Infection.GetMarkOthers(seer, target));
                    break;
            }

            if (seer.Is(CustomRoleTypes.Impostor)) Mark.Append(Scout.GetTargetMark(seer, target));

            switch (seer.GetCustomRole())
            {
                case CustomRoles.Lookout when seer.IsAlive() && target.IsAlive():
                    Mark.Append(ColorString(GetRoleColor(CustomRoles.Lookout), " " + target.PlayerId) + " ");
                    break;
                case CustomRoles.PlagueBearer when PlagueBearer.IsPlagued(lpId, target.PlayerId):
                    Mark.Append($"<color={GetRoleColorCode(CustomRoles.PlagueBearer)}>●</color>");
                    break;
                case CustomRoles.Arsonist:
                    if (seer.IsDousedPlayer(target))
                        Mark.Append($"<color={GetRoleColorCode(CustomRoles.Arsonist)}>▲</color>");
                    else if (
                            Arsonist.CurrentDousingTarget != byte.MaxValue &&
                            Arsonist.CurrentDousingTarget == target.PlayerId
                        )
                        Mark.Append($"<color={GetRoleColorCode(CustomRoles.Arsonist)}>△</color>");

                    break;
                case CustomRoles.Revolutionist:
                    if (seer.IsDrawPlayer(target))
                        Mark.Append($"<color={GetRoleColorCode(CustomRoles.Revolutionist)}>●</color>");
                    else if (
                            Revolutionist.CurrentDrawTarget != byte.MaxValue &&
                            Revolutionist.CurrentDrawTarget == target.PlayerId
                        )
                        Mark.Append($"<color={GetRoleColorCode(CustomRoles.Revolutionist)}>○</color>");

                    break;
                case CustomRoles.Investigator:
                    if (Investigator.CurrentRevealTarget != byte.MaxValue &&
                        Investigator.CurrentRevealTarget == target.PlayerId)
                        Mark.Append($"<color={GetRoleColorCode(CustomRoles.Investigator)}>○</color>");

                    break;
                case CustomRoles.Analyst when (Main.PlayerStates[lpId].Role as Analyst).CurrentTarget.ID == target.PlayerId:
                    Mark.Append($"<color={GetRoleColorCode(CustomRoles.Analyst)}>○</color>");
                    break;
                case CustomRoles.Samurai when (Main.PlayerStates[lpId].Role as Samurai).Target.Id == target.PlayerId:
                    Mark.Append($"<color={GetRoleColorCode(CustomRoles.Samurai)}>○</color>");
                    break;
                case CustomRoles.Puppeteer when Puppeteer.PuppeteerList.ContainsValue(lpId) && Puppeteer.PuppeteerList.ContainsKey(target.PlayerId):
                    Mark.Append($"<color={GetRoleColorCode(CustomRoles.Impostor)}>◆</color>");
                    break;
                case CustomRoles.EvilTracker:
                    Mark.Append(EvilTracker.GetTargetMark(seer, target));
                    break;
                case CustomRoles.Scout:
                    Mark.Append(Scout.GetTargetMark(seer, target));
                    break;
                case CustomRoles.Telecommunication when inTask && self:
                    if (AntiAdminer.IsAdminWatch) additionalSuffixes.Add($"{GetString("AntiAdminerAD")} <size=70%>({AntiAdminer.PlayersNearDevices.Where(x => x.Value.Contains(AntiAdminer.Device.Admin)).Select(x => x.Key.ColoredPlayerName()).Join()})</size>");
                    if (AntiAdminer.IsVitalWatch) additionalSuffixes.Add($"{GetString("AntiAdminerVI")} <size=70%>({AntiAdminer.PlayersNearDevices.Where(x => x.Value.Contains(AntiAdminer.Device.Vitals)).Select(x => x.Key.ColoredPlayerName()).Join()})</size>");
                    if (AntiAdminer.IsDoorLogWatch) additionalSuffixes.Add($"{GetString("AntiAdminerDL")} <size=70%>({AntiAdminer.PlayersNearDevices.Where(x => x.Value.Contains(AntiAdminer.Device.DoorLog)).Select(x => x.Key.ColoredPlayerName()).Join()})</size>");
                    if (AntiAdminer.IsCameraWatch) additionalSuffixes.Add($"{GetString("AntiAdminerCA")} <size=70%>({AntiAdminer.PlayersNearDevices.Where(x => x.Value.Contains(AntiAdminer.Device.Camera)).Select(x => x.Key.ColoredPlayerName()).Join()})</size>");
                    break;
                case CustomRoles.AntiAdminer when inTask && self:
                    if (AntiAdminer.IsAdminWatch) additionalSuffixes.Add(GetString("AntiAdminerAD"));
                    if (AntiAdminer.IsVitalWatch) additionalSuffixes.Add(GetString("AntiAdminerVI"));
                    if (AntiAdminer.IsDoorLogWatch) additionalSuffixes.Add(GetString("AntiAdminerDL"));
                    if (AntiAdminer.IsCameraWatch) additionalSuffixes.Add(GetString("AntiAdminerCA"));
                    break;
                case CustomRoles.Demon:
                    Mark.Append(Demon.TargetMark(seer, target));
                    break;
            }

            Mark.Append(Executioner.TargetMark(seer, target));
            Mark.Append(Follower.TargetMark(seer, target));
            Mark.Append(Romantic.TargetMark(seer, target));
            Mark.Append(Lawyer.LawyerMark(seer, target));
            Mark.Append(Marshall.GetWarningMark(seer, target));

            if (Randomizer.IsShielded(target)) Mark.Append(ColorString(GetRoleColor(CustomRoles.Randomizer), "✚"));

            if (target.AmOwner) Mark.Append(Sniper.GetShotNotify(target.PlayerId));

            if (Roles.Lightning.IsGhost(target)) Mark.Append(ColorString(GetRoleColor(CustomRoles.Lightning), "■"));

            Mark.Append(Medic.GetMark(seer, target));
            Mark.Append(Gaslighter.GetMark(seer, target));
            Mark.Append(AsistingAngel.GetMark(seer, target));
            Mark.Append(Snitch.GetWarningArrow(seer, target));
            Mark.Append(Snitch.GetWarningMark(seer, target));
            Mark.Append(Deathpact.GetDeathpactMark(seer, target));

            Main.LoversPlayers.RemoveAll(x => !x);
            if (!Main.HasJustStarted) Main.LoversPlayers.DoIf(x => !x.Is(CustomRoles.Lovers), x => x.RpcSetCustomRole(CustomRoles.Lovers));

            if (Main.LoversPlayers.Exists(x => x.PlayerId == target.PlayerId) && (Lovers.IsSamePairOrSelf(target.PlayerId, lpId) || !seer.IsAlive()))
                Mark.Append($"<color={GetRoleColorCode(CustomRoles.Lovers)}> ♥</color>");

            if (self)
            {
                additionalSuffixes.Add(Bloodmoon.GetSuffix(seer));
                additionalSuffixes.Add(Haunter.GetSuffix(seer));
                additionalSuffixes.Add(DemonicTracker.GetSuffix(seer));
                additionalSuffixes.Add(Ghostbuttoner.GetSuffix(seer));
                additionalSuffixes.Add(DemonicCrusher.GetSuffix(seer));
                additionalSuffixes.Add(AsistingAngel.GetSuffix(seer));
                if (seer.Is(CustomRoles.Asthmatic)) additionalSuffixes.Add(Asthmatic.GetSuffixText(lpId));
                if (seer.Is(CustomRoles.Sonar)) additionalSuffixes.Add(Sonar.GetSuffix(seer, GameStates.IsMeeting));
                if (seer.Is(CustomRoles.Deadlined)) additionalSuffixes.Add(Deadlined.GetSuffix(seer));
                if (seer.Is(CustomRoles.Allergic)) additionalSuffixes.Add(Allergic.GetSelfSuffix(seer));

                if (Main.PlayerStates[seer.PlayerId].Role is CovenBase { HasNecronomicon: true })
                    Mark.Append($" <{Main.CovenColor}>♤</color>");
            }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.SoloPVP:
                    additionalSuffixes.Add(SoloPVP.GetDisplayHealth(target, self));
                    break;
                case CustomGameMode.FFA:
                    additionalSuffixes.Add(FreeForAll.GetPlayerArrow(seer, target));
                    break;
                case CustomGameMode.StopAndGo when self:
                    additionalSuffixes.Add(StopAndGo.GetSuffixText(seer));
                    break;
                case CustomGameMode.Speedrun when self:
                    additionalSuffixes.Add(Speedrun.GetSuffixText(seer));
                    break;
                case CustomGameMode.HideAndSeek:
                    additionalSuffixes.Add(CustomHnS.GetSuffixText(seer, target));
                    break;
                case CustomGameMode.CaptureTheFlag:
                    additionalSuffixes.Add(CaptureTheFlag.GetSuffixText(seer, target));
                    break;
                case CustomGameMode.RoomRush when self:
                    additionalSuffixes.Add(RoomRush.GetSuffix(seer));
                    break;
                case CustomGameMode.KingOfTheZones when self:
                    additionalSuffixes.Add(KingOfTheZones.GetSuffix(seer));
                    break;
                case CustomGameMode.Quiz when self:
                    additionalSuffixes.Add(Quiz.GetSuffix(seer));
                    break;
                case CustomGameMode.TheMindGame:
                    additionalSuffixes.Add(TheMindGame.GetSuffix(seer, target));
                    break;
                case CustomGameMode.BedWars:
                    additionalSuffixes.Add(BedWars.GetSuffix(seer, target));
                    break;
                case CustomGameMode.Deathrace:
                    additionalSuffixes.Add(Deathrace.GetSuffix(seer, target, false));
                    break;
                case CustomGameMode.Mingle when self:
                    additionalSuffixes.Add(Mingle.GetSuffix(seer));
                    break;
                case CustomGameMode.Snowdown:
                    additionalSuffixes.Add(Snowdown.GetSuffix(seer, target));
                    break;
            }

            if (MeetingStates.FirstMeeting && Main.ShieldPlayer == target.FriendCode && !string.IsNullOrWhiteSpace(target.FriendCode) && !self && Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.SoloPVP or CustomGameMode.FFA)
                additionalSuffixes.Add(GetString("DiedR1Warning"));

            List<string> addSuff = additionalSuffixes.FindAll(x => !string.IsNullOrWhiteSpace(x));
            
            if (addSuff.Count > 0)
            {
                if (Suffix.ToString().RemoveHtmlTags().Length > 0 && Suffix[^1] != '\n')
                    Suffix.Append('\n');
                
                Suffix.Append(string.Join('\n', addSuff));
            }

            if (self && IntroCutsceneDestroyPatch.IntroDestroyTS + 20 > TimeStamp && Main.HasPlayedGM.TryGetValue(Options.CurrentGameMode, out HashSet<string> playedFCs) && !playedFCs.Contains(seer.FriendCode))
                Suffix.Append($"\n\n<#ffffff>{GetString($"GameModeTutorial.{Options.CurrentGameMode}")}</color>\n");

            // Devourer
            if (Devourer.HideNameOfConsumedPlayer.GetBool() && Devourer.PlayerIdList.Any(x => Main.PlayerStates[x].Role is Devourer { IsEnable: true } dv && dv.PlayerSkinsCosumed.Contains(target.PlayerId)))
                realName = GetString("DevouredName");

            if (!self && Options.CurrentGameMode == CustomGameMode.KingOfTheZones && Main.IntroDestroyed && !KingOfTheZones.GameGoing)
                realName = EmptyMessage;

            if (!hideRoleText)
            {
                if (!Options.LargerRoleTextSize.GetBool())
                    roleText = $"<size=1.7>{roleText}</size>\n";
                else
                    roleText += "\n";
            }
            else
                roleText = string.Empty;
            
            alloc = Modules.AllocProbe.Mark("pc.name.mark", alloc);

            string suffix = Suffix.ToString().Trim();
            string newLineBeforeSuffix = !(Options.CurrentGameMode == CustomGameMode.BedWars && !self && GameStates.InGame) ? "\n" : " - ";
            string deathReason = !seer.IsAlive() && seer.KnowDeathReason(target) ? $"{newLineBeforeSuffix}<size=1.5>『{ColorString(GetRoleColor(CustomRoles.Doctor), GetVitalText(target.PlayerId))}』</size>" : string.Empty;
            
            target.cosmetics.nameText.text = $"{roleText}{realName}{deathReason}{Mark}{newLineBeforeSuffix}{suffix}";

            // Camouflage
            if (Camouflage.IsCamouflage) target.cosmetics.nameText.text = $"<size=0>{target.cosmetics.nameText.text}</size>";

            Modules.AllocProbe.Mark("pc.name.fin", alloc);
        }

        Modules.AllocProbe.Mark("pc.name", nameStart);
    }

    public static void AddExtraAbilityUsesOnFinishedTasks(PlayerControl player)
    {
        if (Main.HasJustStarted || !player.IsAlive()) return;

        float add = GetSettingNameAndValueForRole(player.GetCustomRole(), "AbilityChargesWhenFinishedTasks");

        if (Math.Abs(add - float.MaxValue) > 0.5f && add > 0)
        {
            if (player.Is(CustomRoles.Bloodlust)) add *= 5;
            if (player.Is(CustomRoles.Composter)) add *= Composter.AbilityUseGainMultiplier.GetFloat();
            player.RpcIncreaseAbilityUseLimitBy(add);
        }
    }

    public static void LoversSuicide(byte deathId = 0x7f, bool exile = false, bool force = false, bool guess = false)
    {
        if (Main.LoversPlayers.Count == 0 || Options.CurrentGameMode != CustomGameMode.Standard) return;
        if (Lovers.LoverDieConsequence.GetValue() == 0) return;

        int deathPair = Lovers.PairIndexOf(deathId);

        if (deathPair >= 0)
        {
            LoversSuicideForPair(deathPair, deathId, exile, force, guess);
            return;
        }

        // 死者の指定が無い定期呼び出しは全組を見る (同じ組を2回見ても2回目は DeadPairs か生存数で弾かれる)
        List<PlayerControl> lovers = Main.LoversPlayers;

        for (int i = 0; i < lovers.Count; i++)
        {
            PlayerControl lover = lovers[i];
            if (!lover) continue;

            int pair = Lovers.PairIndexOf(lover.PlayerId);
            if (pair >= 0) LoversSuicideForPair(pair, deathId, exile, force, guess);
        }
    }

    private static void LoversSuicideForPair(int pair, byte deathId, bool exile, bool force, bool guess)
    {
        if (Lovers.DeadPairs.Contains(pair) || (Lovers.CountAlive(pair) != 1 && !force)) return;

        List<PlayerControl> pairMembers = Lovers.GetPair(pair);

        PlayerControl partnerPlayer = pairMembers.FirstOrDefault(player => player.PlayerId != deathId && player.IsAlive());
        if (!partnerPlayer) return;

        Lovers.DeadPairs.Add(pair);
        
        // periodic 呼び出し (FixedUpdateCaller.cs) は deathId を渡さず 0x7f のセンチネルで来るため、
        // Main.PlayerStates[0x7f] は必ず引けず、下の「切断なら後追いさせない」ガードが素通りしていた。
        // さらにイントロ中の離脱は OnPlayerLeftPatch 自体が GameStates.IsInGame ガードで丸ごと飛ぶので
        // deathReason も Disconnected にならない。よって離脱は PlayerControl/Data 側からも判定する。
        byte deadLoverId = deathId;

        if (!Main.PlayerStates.ContainsKey(deadLoverId))
        {
            PlayerControl deadLover = pairMembers.FirstOrDefault(x => x && x.PlayerId != partnerPlayer.PlayerId);
            if (!deadLover || !deadLover.Data || deadLover.Data.Disconnected) return;

            deadLoverId = deadLover.PlayerId;
        }

        if (Main.PlayerStates.TryGetValue(deadLoverId, out var deadState) && deadState.deathReason == PlayerState.DeathReason.Disconnected) return;

        if (Lovers.LoverDieConsequence.GetValue() == 2)
        {
            partnerPlayer.MarkDirtySettings();
            PlayerGameOptionsSender.SetDirty(deathId);
            return;
        }

        if (Lovers.LoverSuicideTime.GetValue() != 0 && !exile && !guess) return;

        if (exile)
            CheckForEndVotingPatch.TryAddAfterMeetingDeathPlayers(PlayerState.DeathReason.FollowingSuicide, partnerPlayer.PlayerId);
        else
            partnerPlayer.Suicide(PlayerState.DeathReason.FollowingSuicide);
    }
}

[HarmonyPatch(typeof(Vent), nameof(Vent.ExitVent))]
internal static class ExitVentPatch
{
    public static void Postfix(Vent __instance, [HarmonyArgument(0)] PlayerControl pc)
    {
        Logger.Info($" {pc.GetNameWithRole()}, Vent ID: {__instance.Id} ({__instance.name})", "ExitVent");

        if (pc.AmOwner) LateTask.New(() => HudManager.Instance.SetHudActive(pc, pc.Data.Role, true), 0.1f, log: false);

        if (!AmongUsClient.Instance.AmHost) return;

        if (Main.KillTimers.ContainsKey(pc.PlayerId))
            Main.KillTimers[pc.PlayerId] += 0.5f;

        Drainer.OnAnyoneExitVent(pc);
        VentOpener.OnAnyoneExitVent(pc);

        Main.PlayerStates[pc.PlayerId].Role.OnExitVent(pc, __instance);
        
        LateTask.New(() =>
        {
            if (Options.OverrideVisionInVents.GetBool() && Options.InVentVision.ContainsKey(pc.GetTeam()))
                pc.MarkDirtySettings();
        }, 0.6f);

        if (Options.WhackAMole.GetBool()) LateTask.New(() => pc.TPToRandomVent(), 0.6f, "Whack-A-Mole TP");

        if (!pc.IsModdedClient() && pc.Is(CustomRoles.Haste)) pc.SetKillCooldown(Math.Max(Main.KillTimers[pc.PlayerId], 0.1f));
    }
}

[HarmonyPatch(typeof(Vent), nameof(Vent.EnterVent))]
internal static class EnterVentPatch
{
    public static void Postfix(Vent __instance, [HarmonyArgument(0)] PlayerControl pc)
    {
        Logger.Info($" {pc.GetNameWithRole()}, Vent ID: {__instance.Id} ({__instance.name})", "EnterVent");

        if (pc.AmOwner) LateTask.New(() => HudManager.Instance.SetHudActive(pc, pc.Data.Role, true), 0.1f, log: false);

        if (AmongUsClient.Instance.AmHost && !pc.CanUseVent(__instance.Id) && Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.HideAndSeek && !pc.Is(CustomRoles.Nimble) && !pc.Is(CustomRoles.Bloodlust))
        {
            pc.MyPhysics?.RpcBootFromVent(__instance.Id);
            return;
        }

        Drainer.OnAnyoneEnterVent(pc, __instance);
        Analyst.OnAnyoneEnterVent(pc);
        Roles.Sentry.OnAnyoneEnterVent(pc);
        VentOpener.OnAnyoneEnterVent(pc, __instance);
        VentMaster.OnAnyoneEnterVent(pc);

        switch (pc.GetCustomRole())
        {
            case CustomRoles.Mayor when !Options.UsePets.GetBool() && Mayor.MayorUsedButtonCount.TryGetValue(pc.PlayerId, out int count2) && count2 < Mayor.MayorNumOfUseButton.GetInt():
                if (AmongUsClient.Instance.AmHost) pc.MyPhysics?.RpcBootFromVent(__instance.Id);
                pc.ReportDeadBody(null);
                break;
            case CustomRoles.Vector when !AmongUsClient.Instance.AmHost:
                Main.PlayerStates[pc.PlayerId].Role.OnEnterVent(pc, __instance);
                break;
        }

        if (!AmongUsClient.Instance.AmHost) return;

        if (Main.KillTimers.TryGetValue(pc.PlayerId, out var killTimer) && killTimer > 0f)
            Main.KillTimers[pc.PlayerId] += 0.5f;

        CheckInvalidMovementPatch.ExemptedPlayers.Add(pc.PlayerId);

        Main.LastEnteredVent[pc.PlayerId] = __instance;
        Main.LastEnteredVentLocation[pc.PlayerId] = pc.Pos();

        switch (Options.CurrentGameMode)
        {
            case CustomGameMode.HotPotato:
            case CustomGameMode.Speedrun:
            case CustomGameMode.CaptureTheFlag:
            case CustomGameMode.NaturalDisasters:
            case CustomGameMode.KingOfTheZones:
            case CustomGameMode.TheMindGame:
            case CustomGameMode.Quiz:
            case CustomGameMode.SoloPVP when !SoloPVP.CanVent:
                pc.MyPhysics?.RpcBootFromVent(__instance.Id);
                break;
        }

        if (pc.IsRoleBlocked())
        {
            pc.Notify(BlockedAction.Vent.GetBlockNotify());
            pc.MyPhysics?.RpcExitVent(__instance.Id);
            return;
        }

        if (!Rhapsode.CheckAbilityUse(pc) || Stasis.IsTimeFrozen || TimeMaster.Rewinding)
        {
            pc.MyPhysics?.RpcExitVent(__instance.Id);
            return;
        }

        if (Penguin.IsVictim(pc))
        {
            pc.MyPhysics?.RpcBootFromVent(__instance.Id);
            return;
        }

        if (SoulHunter.IsSoulHunterTarget(pc.PlayerId))
        {
            pc.Notify(GetString("SoulHunterTargetNotifyNoVent"));
            pc.MyPhysics?.RpcBootFromVent(__instance.Id);
            return;
        }

        if (Ventguard.BlockedVents.Contains(__instance.Id) && (!Ventguard.VentguardBlockDoesNotAffectCrew.GetBool() || !pc.IsCrewmate()))
        {
            pc.Notify(GetString("EnteredBlockedVent"));
            pc.MyPhysics?.RpcExitVent(__instance.Id);

            if (Ventguard.VentguardNotifyOnBlockedVentUse.GetBool())
            {
                foreach (PlayerControl ventguard in Main.EnumerateAlivePlayerControls())
                {
                    if (ventguard.Is(CustomRoles.Ventguard))
                        ventguard.Notify(GetString("VentguardNotify"));
                }
            }

            return;
        }

        if (pc.Is(CustomRoles.Circumvent))
            Circumvent.OnEnterVent(pc, __instance);

        if (!pc.CanUseVent(__instance.Id) && Options.CurrentGameMode is CustomGameMode.Standard or CustomGameMode.HideAndSeek && !pc.Is(CustomRoles.Nimble) && !pc.Is(CustomRoles.Bloodlust))
            pc.MyPhysics?.RpcExitVent(__instance.Id);

        if (pc.Is(CustomRoles.Unlucky))
        {
            if (IRandom.Instance.Next(0, 100) < Options.UnluckyVentSuicideChance.GetInt())
                pc.Suicide();
        }

        if (pc.Is(CustomRoles.Damocles)) Damocles.OnEnterVent(pc.PlayerId, __instance.Id);

        Chef.SpitOutFood(pc);

        ShadowPair.OnAnyoneEnterVent(pc, __instance);

        Main.PlayerStates[pc.PlayerId].Role.OnEnterVent(pc, __instance);
        
        if (Options.OverrideVisionInVents.GetBool() && Options.InVentVision.ContainsKey(pc.GetTeam()))
            pc.MarkDirtySettings();

        if (pc.AmOwner)
            Statistics.VentTimes++;
    }
}

[HarmonyPatch(typeof(GameData), nameof(GameData.CompleteTask))]
internal static class GameDataCompleteTaskPatch
{
    public static void Prefix(PlayerControl pc, uint taskId, out bool __state)
    {
        // 本編は済んだタスクや持っていないタスクの完了を数えない。同じ完了が重ねて届いた時に、
        // こちらのタスク数や能力の回数だけが進まないようにする。
        // ホスト以外では、完了より先に済んだ状態の PlayerInfo が届くことがあるので見分けられない
        NetworkedPlayerInfo.TaskInfo info = pc && pc.Data ? pc.Data.FindTaskById(taskId) : null;
        __state = !AmongUsClient.Instance.AmHost || info is { Complete: false };

        if (!__state)
        {
            Logger.Warn($"{pc.GetNameWithRole().RemoveHtmlTags()}: already completed or unknown task (id: {taskId}), not counted", "CompleteTask");
            return;
        }

        Workhorse.OnCompleteTask(pc);
        Capitalist.AddTaskForPlayer(pc);
    }
    
    public static void Postfix(PlayerControl pc, uint taskId, bool __state)
    {
        if (!__state) return;
        if (MeetingHud.Instance && MeetingHud.Instance.state != MeetingHud.MeetingStates.Animating) return;

        if (Options.CurrentGameMode == CustomGameMode.HideAndSeek && CustomHnS.PlayerRoles[pc.PlayerId].Interface.Team == Team.Crewmate && pc.IsAlive())
        {
            var task = pc.myTasks.Find((Il2CppSystem.Predicate<PlayerTask>)(x => taskId == x.Id));
            Hider.OnSpecificTaskComplete(pc, task);
        }
        
        try
        {
            if (pc.IsAlive())
            {
                var task = pc.myTasks.Find((Il2CppSystem.Predicate<PlayerTask>)(x => taskId == x.Id));
                Benefactor.OnTaskComplete(pc, task);
            }
        }
        catch (Exception e) { ThrowException(e); }

        Logger.Info($"TaskComplete: {pc.GetNameWithRole().RemoveHtmlTags()}", "CompleteTask");
        Main.PlayerStates[pc.PlayerId].UpdateTask(pc);
        NotifyRoles(SpecifySeer: pc, SpecifyTarget: pc);
    }
}

[HarmonyPatch(typeof(GameManager), nameof(GameManager.OnPlayerDeath))]
static class GameManagerOnPlayerDeathPatch
{
    public static void Prefix([HarmonyArgument(0)] PlayerControl player, [HarmonyArgument(1)] ref bool assignGhostRole)
    {
        if (!ReportDeadBodyPatch.MeetingStarted && !GameStates.IsMeeting && Main.PlayerStates.Values.Any(x => x.Role is SoulCollector sc && sc.ToExile.Contains(player.PlayerId)))
            assignGhostRole = false;
    }
}

[HarmonyPatch(typeof(LogicRoleSelectionNormal), nameof(LogicRoleSelectionNormal.OnPlayerDeath))]
static class LogicRoleSelectionNormalOnPlayerDeathPatch
{
    public static void Prefix([HarmonyArgument(0)] PlayerControl player, [HarmonyArgument(1)] ref bool assignGhostRole)
    {
        if (!ReportDeadBodyPatch.MeetingStarted && !GameStates.IsMeeting && Main.PlayerStates.Values.Any(x => x.Role is SoulCollector sc && sc.ToExile.Contains(player.PlayerId)))
            assignGhostRole = false;
    }
}

[HarmonyPatch(typeof(RoleManager), nameof(RoleManager.AssignRoleOnDeath))]
static class RoleManagerAssignRoleOnDeathPatch
{
    public static bool Prefix([HarmonyArgument(0)] PlayerControl player)
    {
        if (GameStates.IsEnded) return false; // GAMEEND teardown: skip vanilla AssignRoleOnDeath, which NREs iterating destroyed native objects
        return ReportDeadBodyPatch.MeetingStarted || GameStates.IsMeeting || !Main.PlayerStates.Values.Any(x => x.Role is SoulCollector sc && sc.ToExile.Contains(player.PlayerId));
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.Die))]
public static class PlayerControlDiePatch
{
    public static void Prefix(PlayerControl __instance, [HarmonyArgument(1)] ref bool assignGhostRole)
    {
        if (!ReportDeadBodyPatch.MeetingStarted && !GameStates.IsMeeting && Main.PlayerStates.Values.Any(x => x.Role is SoulCollector sc && sc.ToExile.Contains(__instance.PlayerId)))
            assignGhostRole = false;
    }
    
    public static void Postfix(PlayerControl __instance)
    {
        if (!AmongUsClient.Instance.AmHost) return;
        
        PetsHelper.RpcRemovePet(__instance);
        
        if (!Main.LIMap) return;
        
        LateTask.New(() =>
        {
            if (Main.PlayerStates.TryGetValue(__instance.PlayerId, out var state) && !state.IsDead)
            {
                state.IsDead = true;
                var sender = CustomRpcSender.Create($"LIDeathSync:{__instance.GetRealName()}", SendOption.Reliable);
                var hasValue = sender.SyncGeneralOptions(__instance);
                sender.SendMessage(dispose: !hasValue);
            }
        }, 0.2f);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.Revive))]
static class PlayerControlRevivePatch
{
    public static void Postfix(PlayerControl __instance)
    {
        if (!AmongUsClient.Instance.AmHost || !Main.LIMap) return;

        LateTask.New(() =>
        {
            if (Main.PlayerStates.TryGetValue(__instance.PlayerId, out var state) && state.IsDead)
            {
                state.IsDead = false;
                var sender = CustomRpcSender.Create($"LIReviveSync:{__instance.GetRealName()}", SendOption.Reliable);
                var hasValue = sender.SyncGeneralOptions(__instance);
                sender.SendMessage(dispose: !hasValue);
                __instance.TP(FastVector2.TryGetClosest(__instance.Pos(), Main.EnumerateAlivePlayerControls().Without(__instance).Select(x => x.Pos()).Concat(ShipStatus.Instance.AllVents.Select(x => new Vector2(x.transform.position.x, x.transform.position.y + 0.3636f))), out Vector2 closest) ? closest : Vector2.zero);
            }
        }, 0.2f);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CheckSporeTrigger))]
public static class PlayerControlCheckSporeTriggerPatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] Mushroom mushroom)
    {
        Logger.Info($"{__instance.GetNameWithRole()}, mushroom: {mushroom.name} / {mushroom.Id}, at {mushroom.origPosition}", "Spore Trigger");
        return !AmongUsClient.Instance.AmHost || !Options.DisableSporeTriggerOnFungle.GetBool();
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CheckUseZipline))]
public static class PlayerControlCheckUseZiplinePatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target, [HarmonyArgument(1)] ZiplineBehaviour ziplineBehaviour, [HarmonyArgument(2)] bool fromTop)
    {
        Logger.Info($"{__instance.GetNameWithRole()}, target: {target.GetNameWithRole()}, {(fromTop ? $"from Top, travel time: {ziplineBehaviour.downTravelTime}s" : $"from Bottom, travel time: {ziplineBehaviour.upTravelTime}s")}", "Zipline Use");

        if (Options.CurrentGameMode == CustomGameMode.Deathrace) return true;
        
        if (AmongUsClient.Instance.AmHost)
        {
            if (Options.DisableZiplineFromTop.GetBool() && fromTop) return false;
            if (Options.DisableZiplineFromUnder.GetBool() && !fromTop) return false;

            if (__instance.Is(CustomRoleTypes.Coven) && Options.DisableZiplineForCoven.GetBool()) return false;
            if (__instance.IsImpostor() && Options.DisableZiplineForImps.GetBool()) return false;
            if (__instance.GetCustomRole().IsNeutral() && Options.DisableZiplineForNeutrals.GetBool()) return false;
            if (__instance.IsCrewmate() && Options.DisableZiplineForCrew.GetBool()) return false;

            // 波動砲のチャージ中は移動を縛られている側なので、ジップラインでも抜け出せない
            if (JackalHadouHo.IsInShotSequence(__instance.PlayerId) || SheriffHadouHo.IsInShotSequence(__instance.PlayerId)) return false;
        }

        return true;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.ProtectPlayer))]
internal static class PlayerControlProtectPlayerPatch
{
    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] PlayerControl target)
    {
        Logger.Info($"{__instance.GetNameWithRole().RemoveHtmlTags()} => {target.GetNameWithRole().RemoveHtmlTags()}", "ProtectPlayer");
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RemoveProtection))]
internal static class PlayerControlRemoveProtectionPatch
{
    public static void Postfix(PlayerControl __instance)
    {
        Logger.Info($"{__instance.GetNameWithRole().RemoveHtmlTags()}", "RemoveProtection");
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcSetRole))]
internal static class PlayerControlSetRolePatch
{
    public static bool Prefix(PlayerControl __instance, [HarmonyArgument(0)] ref RoleTypes roleType, [HarmonyArgument(1)] ref bool canOverrideRole)
    {
        canOverrideRole = true;

        // Skip after first assign
        if (StartGameHostPatch.RpcSetRoleReplacer.BlockSetRole) return true;

        string targetName = __instance.GetNameWithRole();
        Logger.Info($"{targetName} => {roleType}", "PlayerControl.RpcSetRole");
        // ShipStatus.Instance is null in the lobby / before the map finishes loading. Reading
        // `.enabled` on null threw an NRE on every RpcSetRole, which made the IL2CPP trampoline
        // swallow the exception and SKIP the original RpcSetRole. Guard with the Unity null check
        // so the prefix returns true (runs vanilla) instead of throwing. (2026-06-01)
        if (!ShipStatus.Instance || !ShipStatus.Instance.enabled) return true;

        if (roleType is RoleTypes.CrewmateGhost or RoleTypes.ImpostorGhost)
        {
            // A kill hands out the ghost role before the death is recorded here; hold it back so the right one goes out first.
            if (__instance.IsAlive() && GhostRolesManager.DeferDeathGhostRole(__instance)) return false;

            roleType = __instance.GetGhostRoleBasis();
        }

        return true;
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.CoSetRole))]
internal static class PlayerControlLocalSetRolePatch
{
    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] RoleTypes role)
    {
        if (!AmongUsClient.Instance.AmHost && !GameStates.IsModHost)
        {
            CustomRoles moddedRole = role switch
            {
                RoleTypes.Impostor => CustomRoles.ImpostorEndKnot,
                RoleTypes.Phantom => CustomRoles.PhantomEndKnot,
                RoleTypes.Shapeshifter => CustomRoles.ShapeshifterEndKnot,
                RoleTypes.Crewmate => CustomRoles.CrewmateEndKnot,
                RoleTypes.Engineer => CustomRoles.EngineerEndKnot,
                RoleTypes.Noisemaker => CustomRoles.NoisemakerEndKnot,
                RoleTypes.Scientist => CustomRoles.ScientistEndKnot,
                RoleTypes.Tracker => CustomRoles.TrackerEndKnot,
                RoleTypes.Detective => CustomRoles.DetectiveEndKnot,
                RoleTypes.Viper => CustomRoles.ViperEndKnot,
                _ => CustomRoles.NotAssigned
            };

            if (moddedRole != CustomRoles.NotAssigned) Main.PlayerStates[__instance.PlayerId].SetMainRole(moddedRole);
        }
    }
}

// デシンク役職のホストは、イントロ明けに全員の RoleBehaviour を CanBeKilled=true・名前色白にしてキル対象にし、自分の役職は停電の視界変化を受けないようにしている。
// 会議明けの役職戻しや蘇生などで SetRole が走ると RoleBehaviour が新しく作られて既定値 (インポスター系は CanBeKilled=false) に戻り、
// インポスターにキルボタンが反応しなくなるため、作り直された役職にも同じ設定を当て直す。
[HarmonyPatch(typeof(RoleManager), nameof(RoleManager.SetRole))]
internal static class HostDesyncKeepTargetsKillablePatch
{
    public static void Postfix([HarmonyArgument(0)] PlayerControl targetPlayer)
    {
        try
        {
            if (!AmongUsClient.Instance.AmHost || !Main.IntroDestroyed || !GameStates.IsInGame || !targetPlayer) return;

            PlayerControl lp = PlayerControl.LocalPlayer;
            if (!lp || !lp.HasDesyncRole()) return;

            RoleBehaviour role = targetPlayer.Data ? targetPlayer.Data.Role : null;
            if (!role) return;

            role.CanBeKilled = true;
            targetPlayer.cosmetics.SetNameColor(Color.white);
            role.NameColor = Color.white;

            // 自分の役職が作り直された時は、イントロ明けと同じく停電の視界変化を受けない設定に戻す
            if (targetPlayer.AmOwner) role.AffectedByLightAffectors = false;
        }
        catch (Exception e) { ThrowException(e); }
    }
}

// Android の本編はこの関数を this なしで呼ぶので、Main.Load で this を読まないフックを当てる
#if !ANDROID
[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.AssertWithTimeout))]
internal static class AssertWithTimeoutPatch
{
    public static bool Prefix()
    {
        return false;
    }
}
#endif

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.MixUpOutfit))]
public static class PlayerControlMixupOutfitPatch
{
    public static void Postfix(PlayerControl __instance)
    {
        if (!__instance.IsAlive()) return;

        if (PlayerControl.LocalPlayer.Data.Role.IsImpostor && // Has Impostor role behavior
            !PlayerControl.LocalPlayer.Is(Team.Impostor) && // Not an actual Impostor
            PlayerControl.LocalPlayer.GetCustomRole().GetDYRole() is RoleTypes.Impostor or RoleTypes.Shapeshifter or RoleTypes.Phantom) // Has Desynced Impostor role
            __instance.cosmetics.ToggleNameVisible(false);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.FixMixedUpOutfit))]
public static class PlayerControlFixMixedUpOutfitPatch
{
    public static void Postfix(PlayerControl __instance)
    {
        if (!__instance.IsAlive()) return;

        __instance.cosmetics.ToggleNameVisible(true);
    }
}

[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.ShouldProcessRpc))]
internal static class ShouldProcessRpcPatch
{
    // Since the stupid AU code added a check for RPC processing for outfit players, we need to patch this
    // Always return true because the check is absolutely pointless
    public static bool Prefix(ref bool __result)
    {
        __result = true;
        return false;
    }
}

// 装飾名 dirty-check (FixedUpdatePatch.LastBroadcastName) のミラー同期フック。
// LobbyCorpses の名前復元や Camouflage 解除などが生名を RpcSetName すると、実際の表示は
// 素の名前に戻るのにキャッシュには装飾名が残り、FixedUpdate が「送信済み」と誤判定して
// 二度と再送しない (チャット送信までホストタグが消えたままになる)。
// どの経路の RpcSetName でもキャッシュを「実際に送った名前」で上書きすることで、
// ApplySuffix の望む名前と実表示がズレた時だけ次 tick に1回再送される。
// 逆に送った名前が ApplySuffix と一致していれば再送ゼロ (破棄方式と違い重複送信しない)。
[HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.RpcSetName))]
internal static class RpcSetNameMirrorCachePatch
{
    public static void Postfix(PlayerControl __instance, [HarmonyArgument(0)] string name)
    {
        FixedUpdatePatch.LastBroadcastName[__instance.PlayerId] = name;
    }
}

[HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.RpcBootFromVent))]
internal static class BootFromVentPatch
{
    public static bool Prefix(PlayerPhysics __instance)
    {
        return !GameStates.IsInTask || ExileController.Instance || !__instance || !__instance.myPlayer || !__instance.myPlayer.IsAlive() || !__instance.myPlayer.Is(CustomRoles.Nimble);
    }
}
