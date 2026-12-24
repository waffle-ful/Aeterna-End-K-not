using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AmongUs.GameOptions;
using EndKnot.Gamemodes;
using EndKnot.Modules.Ekm;
using EndKnot.Roles;
using Hazel;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using InnerNet;
using Mathf = UnityEngine.Mathf;

// ReSharper disable ForCanBeConvertedToForeach

namespace EndKnot.Modules;

public sealed class PlayerGameOptionsSender(PlayerControl player) : GameOptionsSender
{
    public PlayerControl player = player;

    private static IGameOptions BasedGameOptions =>
        Main.RealOptionsData.Restore(new NormalGameOptionsV12(new UnityLogger().CastFast<ILogger>()).CastFast<IGameOptions>());

    protected override bool IsDirty { get; set; }

    // SkipTasks 中に捨てられるのは下の SendOptionsArray を通る「他クライアントへの送信」だけ。
    // AmOwner (ホスト自身) の枝は SendGameOptionsAsync でローカル適用するだけで送信しないため、
    // 窓中も従来どおり走らせる (ここまで止めるとホスト自身の設定反映が2秒遅れる)。
    // 懐中電灯の点け直しの間は、送ったかくれんぼ型の設定を上書きしない (終わりに Flashlight が送り直す)
    protected override bool SendSuppressed => (AntiBlackout.SkipTasks && !player.AmOwner) || SeekerBody.InWindow || (player != null && Flashlight.SuppressesSend(player.PlayerId));

    public static void SetDirty(byte playerId)
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender sender && sender.player.PlayerId == playerId)
            {
                sender.SetDirty();
                break; // Only one sender can have the same player id
            }
        }
    }

    // 強制即送信は dirty-check を通らないので、毎フレーム呼ぶ経路があると
    // フル GameOptions 配列がその回数ぶん飛ぶ。秒あたりの本数を測るための計器。
    private static long ForceSendMeterSecond;
    private static int ForceSendMeterCount;
    private static int ForceSendMeterTotal;

    private static void NoteForceSend()
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (now != ForceSendMeterSecond)
            {
                if (ForceSendMeterCount >= 5)
                    Logger.Warn($"FORCESENDOPT n={ForceSendMeterCount}/s total={ForceSendMeterTotal}", "PlayerGameOptionsSender");

                ForceSendMeterSecond = now;
                ForceSendMeterCount = 0;
            }

            ForceSendMeterCount++;
            ForceSendMeterTotal++;
        }
        catch { /* 計器は送信を止めてはいけない */ }
    }

    private static DataFlagRateLimiter.QueuedAction LastQueuedSend;

    /// <summary>この人への設定が、今は送られずに見送られるか</summary>
    public static bool IsSendSuppressed(byte playerId)
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            if (AllSenders[index] is PlayerGameOptionsSender sender && sender.player && sender.player.PlayerId == playerId)
                return sender.SendSuppressed;
        }

        return false;
    }

    /// <summary>この人へ設定をすぐ送る。返す関数は、送る数の制限の列やまとめ送りを抜けて実際に送り終えたら true になる</summary>
    public static Func<bool> ForceSendImmediately(byte playerId)
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender sender && sender.player.PlayerId == playerId)
            {
                // 同期経路の同型欠陥: SkipTasks 中の non-owner は下の SendOptionsArray が丸ごと no-op なのに
                // dirty だけ消費されて再送されなくなる (SyncSettings() の実体がここ — 呼び出し側は dirty を
                // 立てずに即送信を頼むので、素通しすると変更が永久に失われる)。抑止中は dirty を立てて
                // 窓明けの非同期ループに送信を委ねる。
                if (sender.SendSuppressed)
                {
                    sender.IsDirty = true;
                    break;
                }

                NoteForceSend();
                ForceWaitFrame = true;
                LastQueuedSend = null;
                sender.SendGameOptions();
                sender.IsDirty = false;

                if (sender.player.AmOwner) break;

                if (LastQueuedSend is { } queued) return () => queued.Done;

                MessageWriter packed = PackedWriter;
                if (packed != null) return () => !ReferenceEquals(PackedWriter, packed);
                break; // Only one sender can have the same player id
            }
        }

        return static () => true;
    }

    public static void SendAllImmediately()
    {
        if (AntiBlackout.SkipTasks) return;

        ForceWaitFrame = true;
        
        if (PackedWriterMessages > 0 && PackedWriter != null)
        {
            PackedWriter.EndMessage();
            var capturedWriter = PackedWriter;
            EarlyWarning.OnPacket("PlayerGameOptionsSender.PackedFlush", capturedWriter.Length, capturedWriter.Length, "Reliable");
            DataFlagRateLimiter.Enqueue(() =>
            {
                AmongUsClient.Instance.SendOrDisconnect(capturedWriter);
                capturedWriter.Recycle();
            }, cleanup: capturedWriter.Recycle);
        }

        PackedWriter = MessageWriter.Get(SendOption.Reliable);
        PackedWriter.StartMessage(26);
        PackedWriter.WritePacked(AmongUsClient.Instance.GameId);
        PackedWriterMessages = 0;
        
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender { IsDirty: true } sender)
            {
                // 子ゼロの packing バンドルは単独で 100% キックされる — 分割条件に「子が 1 つ以上」を掛ける
                if (PackedWriter != null && PackedWriterMessages > 0 && (PackedWriter.Length > 500 || PackedWriterMessages >= AmongUsClient.Instance.GetMaxMessagePackingLimit()))
                {
                    PackedWriter.EndMessage();
                    var capturedWriter = PackedWriter;
                    EarlyWarning.OnPacket("PlayerGameOptionsSender.PackedFlush", capturedWriter.Length, capturedWriter.Length, "Reliable");
                    DataFlagRateLimiter.Enqueue(() =>
                    {
                        AmongUsClient.Instance.SendOrDisconnect(capturedWriter);
                        capturedWriter.Recycle();
                    }, cleanup: capturedWriter.Recycle);
                    PackedWriterMessages = 0;
                    PackedWriter = MessageWriter.Get(SendOption.Reliable);
                    PackedWriter.StartMessage(26);
                    PackedWriter.WritePacked(AmongUsClient.Instance.GameId);
                }
                
                sender.SendGameOptions();
                sender.IsDirty = false;
            }
        }
        
        if (PackedWriter != null)
        {
            if (PackedWriterMessages > 0)
            {
                PackedWriter.EndMessage();
                var capturedWriter = PackedWriter;
                EarlyWarning.OnPacket("PlayerGameOptionsSender.PackedFlush", capturedWriter.Length, capturedWriter.Length, "Reliable");
                DataFlagRateLimiter.Enqueue(() =>
                {
                    AmongUsClient.Instance.SendOrDisconnect(capturedWriter);
                    capturedWriter.Recycle();
                }, cleanup: capturedWriter.Recycle);
            }
            else
            {
                PackedWriter.Recycle();
            }
        }

        PackedWriter = null;
        PackedWriterMessages = 0;
    }

    public static void SetDirtyToAll()
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender sender)
                sender.SetDirty();
        }
    }

    // For lights call/fix
    public static void SetDirtyToAllV2()
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender { IsDirty: false } sender && sender.player.IsAlive() && (sender.player.HasDesyncRole() || sender.player.GetCustomRole() is CustomRoles.Transporter or CustomRoles.Lighter or CustomRoles.Doomsayer || sender.player.Is(CustomRoles.Torch) || sender.player.Is(CustomRoles.Mare) || sender.player.Is(CustomRoles.Sleep) || sender.player.Is(CustomRoles.Moon) || Beacon.IsAffectedPlayer(sender.player.PlayerId)))
                sender.SetDirty();
        }
    }

    // For Grenadier blidning/restoring
    public static void SetDirtyToAllV3()
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender { IsDirty: false } sender && sender.player.IsAlive() && ((Grenadier.GrenadierBlinding.Count > 0 && (sender.player.IsImpostor() || (sender.player.GetCustomRole().IsNeutral() && Options.GrenadierCanAffectNeutral.GetBool()))) || (Grenadier.MadGrenadierBlinding.Count > 0 && !sender.player.GetCustomRole().IsImpostorTeam() && !sender.player.Is(CustomRoles.Madmate))))
                sender.SetDirty();
        }
    }

    // For players with kill buttons
    public static void SetDirtyToAllV4()
    {
        for (var index = 0; index < AllSenders.Count; index++)
        {
            GameOptionsSender allSender = AllSenders[index];

            if (allSender is PlayerGameOptionsSender { IsDirty: false } sender && sender.player.IsAlive() && sender.player.CanUseKillButton())
                sender.SetDirty();
        }
    }

    private void SetDirty()
    {
        IsDirty = true;
    }

    protected override void SendGameOptions()
    {
        if (player.AmOwner)
        {
            IGameOptions opt = BuildGameOptions();

            if (GameManager.Instance?.LogicComponents != null)
            {
                LogicOptions lo = GameManager.Instance.LogicOptions;
                if (lo != null && GameManager.Instance.LogicComponents.IndexOf(lo) >= 0)
                    lo.SetGameOptions(opt);
            }

            GameOptionsManager.Instance.CurrentGameOptions = opt;
        }
        else
            base.SendGameOptions();
    }

    protected override IEnumerator SendGameOptionsAsync()
    {
        if (player.AmOwner)
        {
            IGameOptions opt = BuildGameOptions();

            if (GameManager.Instance?.LogicComponents != null)
            {
                foreach (GameLogicComponent com in GameManager.Instance.LogicComponents)
                {
                    LogicOptions lo = GameManager.Instance?.LogicOptions;
                    if (com != null && lo != null && com.Pointer == lo.Pointer)
                        lo.SetGameOptions(opt);

                    if (ShouldYieldFrame())
                    {
                        yield return null;
                        OnFrameResumed();
                    }
                }
            }

            GameOptionsManager.Instance.CurrentGameOptions = opt;
        }
        else
        {
            // マネージド IEnumerator の直接 yield はラッパーリークするため手動ポンプ (基底の ShouldYieldFrame コメント参照)
            IEnumerator inner = base.SendGameOptionsAsync();
            while (inner.MoveNext()) yield return inner.Current;
        }
    }
    
    protected override void SendOptionsArray(Il2CppStructArray<byte> optionArray, byte logicOptionsIndex)
    {
        if (AntiBlackout.SkipTasks) return;

        if (PackedWriter == null)
        {
            LastQueuedSend = DataFlagRateLimiter.Enqueue(() =>
            {
                MessageWriter writer = MessageWriter.Get(SendOption.Reliable);

                writer.StartMessage(6);
                {
                    writer.Write(AmongUsClient.Instance.GameId);
                    writer.WritePacked(player.OwnerId);

                    writer.StartMessage(1);
                    {
                        writer.WritePacked(GameManager.Instance.NetId);
                        writer.StartMessage(logicOptionsIndex);
                        {
                            writer.WriteBytesAndSize(optionArray);
                        }
                        writer.EndMessage();
                    }
                    writer.EndMessage();
                }

                writer.EndMessage();

                AmongUsClient.Instance.SendOrDisconnect(writer);
                writer.Recycle();
            });
            return;
        }

        PackedWriterMessages++;
        
        PackedWriter.StartMessage(6);
        {
            PackedWriter.Write(AmongUsClient.Instance.GameId);
            PackedWriter.WritePacked(player.OwnerId);

            PackedWriter.StartMessage(1);
            {
                PackedWriter.WritePacked(GameManager.Instance.NetId);
                PackedWriter.StartMessage(logicOptionsIndex);
                {
                    PackedWriter.WriteBytesAndSize(optionArray);
                }
                PackedWriter.EndMessage();
            }
            PackedWriter.EndMessage();
        }
        PackedWriter.EndMessage();
    }

    /// <summary>
    /// 組み立てた設定を、この人にだけ送る数の制限の列に並べて送る (Flashlight)。
    /// shouldSend が false を返したら送らない。送れたら onSent を呼ぶ
    /// </summary>
    public void SendOptionsQueued(IGameOptions opt, Func<bool> shouldSend, Action onSent)
    {
        if (player == null || player.AmOwner || opt == null) return;
        Il2CppStructArray<byte> array = SerializeOptions(SanitizeForOfficialServer(opt));

        DataFlagRateLimiter.Enqueue(() =>
        {
            if (shouldSend != null && !shouldSend()) return;
            if (WriteOptionsTo(array)) onSent?.Invoke();
        });
    }

    /// <summary>組み立てた設定を、この人にだけ列を通さずすぐ送る (会議の直前の Flashlight の戻し)</summary>
    public void SendOptionsNow(IGameOptions opt)
    {
        if (player == null || player.AmOwner || opt == null) return;
        WriteOptionsTo(SerializeOptions(SanitizeForOfficialServer(opt)));
    }

    private bool WriteOptionsTo(Il2CppStructArray<byte> optionArray)
    {
        GameManager gm = GameManager.Instance;
        if (gm == null || gm.LogicComponents == null || player == null || player.OwnerId < 0 || !AmongUsClient.Instance) return false;
        LogicOptions logicOptions = gm.LogicOptions;
        if (logicOptions == null) return false;
        int index = gm.LogicComponents.IndexOf(logicOptions);
        if (index < 0) return false;

        MessageWriter writer = MessageWriter.Get(SendOption.Reliable);

        try
        {
            writer.StartMessage(6);
            writer.Write(AmongUsClient.Instance.GameId);
            writer.WritePacked(player.OwnerId);
            writer.StartMessage(1);
            writer.WritePacked(gm.NetId);
            writer.StartMessage((byte)index);
            writer.WriteBytesAndSize(optionArray);
            writer.EndMessage();
            writer.EndMessage();
            writer.EndMessage();
            AmongUsClient.Instance.SendOrDisconnect(writer);
        }
        finally { writer.Recycle(); }

        return true;
    }

    public static void RemoveSender(PlayerControl player)
    {
        PlayerGameOptionsSender sender = AllSenders.OfType<PlayerGameOptionsSender>()
            .FirstOrDefault(sender => sender.player.PlayerId == player.PlayerId);

        if (sender == null) return;

        sender.player = null;
        AllSenders.Remove(sender);
    }

    public override IGameOptions BuildGameOptions()
    {
        try
        {
            Main.RealOptionsData ??= new(GameOptionsManager.Instance.CurrentGameOptions);

            IGameOptions opt = BasedGameOptions;
            AURoleOptions.SetOpt(opt);
            PlayerState state = Main.PlayerStates[player.PlayerId];
            opt.BlackOut(state.IsBlackOut);

            CustomRoles role = player.GetCustomRole();
            RoleTypes roleTypes = player.GetRoleTypes();

            if (player.inVent && Options.OverrideVisionInVents.GetBool() && Options.InVentVision.TryGetValue(player.GetTeam(), out var option))
            {
                var value = option.GetFloat();
                opt.SetFloat(FloatOptionNames.CrewLightMod, value);
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, value);
            }

            switch (Options.CurrentGameMode)
            {
                case CustomGameMode.FFA:
                {
                    if (FreeForAll.FFALowerVisionList.ContainsKey(player.PlayerId))
                    {
                        opt.SetVision(true);
                        opt.SetFloat(FloatOptionNames.CrewLightMod, FreeForAll.FFALowerVision.GetFloat());
                        opt.SetFloat(FloatOptionNames.ImpostorLightMod, FreeForAll.FFALowerVision.GetFloat());
                    }
                    else SetMaxVision();

                    break;
                }
                case CustomGameMode.CaptureTheFlag:
                {
                    CaptureTheFlag.ApplyGameOptions();
                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.Snowdown:
                {
                    Snowdown.ApplyGameOptions();
                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.NaturalDisasters:
                {
                    SetMaxVision();
                    NaturalDisasters.ApplyGameOptions(opt, player.PlayerId);
                    break;
                }
                case CustomGameMode.RoomRush when RoomRush.VentLimit.TryGetValue(player.PlayerId, out int vl) && vl > 0:
                {
                    AURoleOptions.EngineerCooldown = 0.01f;
                    AURoleOptions.EngineerInVentMaxTime = 0f;
                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.Mingle:
                case CustomGameMode.RoomRush:
                case CustomGameMode.Speedrun:
                case CustomGameMode.HotPotato:
                {
                    SetMaxVision();
                    break;
                }
                case CustomGameMode.Deathrace:
                case CustomGameMode.BedWars:
                {
                    AURoleOptions.PhantomCooldown = 0.1f;
                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.Quiz:
                {
                    try
                    {
                        AURoleOptions.GuardianAngelCooldown = 900f;
                        AURoleOptions.ProtectionDurationSeconds = 0.01f;
                    }
                    catch (Exception e) { Utils.ThrowException(e); }

                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.StopAndGo:
                {
                    try
                    {
                        AURoleOptions.EngineerCooldown = 1f;
                        AURoleOptions.EngineerInVentMaxTime = 300f;
                    }
                    catch (Exception e) { Utils.ThrowException(e); }

                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.HideAndSeek:
                {
                    CustomHnS.ApplyGameOptions(opt, player);
                    break;
                }
                case CustomGameMode.TheMindGame:
                {
                    try { AURoleOptions.PhantomCooldown = 0.1f; }
                    catch (Exception e) { Utils.ThrowException(e); }

                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.KingOfTheZones:
                case CustomGameMode.SoloPVP:
                {
                    try { AURoleOptions.GuardianAngelCooldown = 900f; }
                    catch (Exception e) { Utils.ThrowException(e); }

                    goto case CustomGameMode.RoomRush;
                }
                case CustomGameMode.Standard:
                {
                    President.OnAnyoneApplyGameOptions(opt);
                    
                    AURoleOptions.ViperDissolveTime = ImpostorVanillaRoles.ViperDissolveTime.GetFloat(); // can't be desynced
                    AURoleOptions.SpiritGuideCooldown = Influencer.CooldownSeconds;

                    float playerSpeed = Main.AllPlayerSpeed.GetValueOrDefault(player.PlayerId);
                    bool frozen = Mathf.Approximately(playerSpeed, Main.MinSpeed);
                    bool inverted = playerSpeed < 0f;
            
                    foreach (CustomRoles subRole in state.SubRoles)
                    {
                        if (subRole.IsGhostRole())
                        {
                            AURoleOptions.GuardianAngelCooldown = 5f;
                            continue;
                        }

                        switch (subRole)
                        {
                            case CustomRoles.Watcher:
                            {
                                opt.SetBool(BoolOptionNames.AnonymousVotes, false);
                                break;
                            }
                            case CustomRoles.Flash when !frozen:
                            {
                                Main.AllPlayerSpeed[player.PlayerId] = inverted ? -Options.FlashSpeed.GetFloat() : Options.FlashSpeed.GetFloat();
                                break;
                            }
                            case CustomRoles.Giant when !frozen:
                            {
                                Main.AllPlayerSpeed[player.PlayerId] = inverted ? -Options.GiantSpeed.GetFloat() : Options.GiantSpeed.GetFloat();
                                break;
                            }
                            case CustomRoles.Mare when !frozen && Options.MareHasIncreasedSpeed.GetBool():
                            {
                                Main.AllPlayerSpeed[player.PlayerId] = inverted ? -Options.MareSpeedDuringLightsOut.GetFloat() : Options.MareSpeedDuringLightsOut.GetFloat();
                                break;
                            }
                            case CustomRoles.Sleep when player.IsAlive() && Utils.IsActive(SystemTypes.Electrical):
                            {
                                SetBlind();
                                Main.AllPlayerSpeed[player.PlayerId] = Main.MinSpeed;
                                break;
                            }
                            case CustomRoles.Torch:
                            {
                                if (!Utils.IsActive(SystemTypes.Electrical))
                                {
                                    opt.SetVision(true);
                                    opt.SetFloat(FloatOptionNames.CrewLightMod, Options.TorchVision.GetFloat());
                                    opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.TorchVision.GetFloat());
                                }
                                else if (!Options.TorchAffectedByLights.GetBool())
                                {
                                    opt.SetVision(true);
                                    opt.SetFloat(FloatOptionNames.CrewLightMod, Options.TorchVision.GetFloat() * 5);
                                    opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.TorchVision.GetFloat() * 5);
                                }

                                break;
                            }
                            case CustomRoles.Moon when Utils.IsActive(SystemTypes.Electrical):
                            {
                                opt.SetFloat(FloatOptionNames.CrewLightMod, Main.DefaultCrewmateVision * 5);
                                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Main.DefaultImpostorVision);
                                break;
                            }
                            case CustomRoles.Eclipsed:
                            {
                                Eclipsed.ApplyGameOptions(opt, player.PlayerId);
                                break;
                            }
                            case CustomRoles.MagicHand:
                            {
                                opt.SetInt(Int32OptionNames.KillDistance, MagicHand.KillDistance.GetInt());
                                break;
                            }
                            case CustomRoles.Bewilder when !Utils.IsActive(SystemTypes.Electrical):
                            {
                                opt.SetVision(false);
                                opt.SetFloat(FloatOptionNames.CrewLightMod, Options.BewilderVision.GetFloat());
                                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.BewilderVision.GetFloat());
                                break;
                            }
                            case CustomRoles.Sunglasses when !Utils.IsActive(SystemTypes.Electrical):
                            {
                                opt.SetVision(false);
                                opt.SetFloat(FloatOptionNames.CrewLightMod, Options.SunglassesVision.GetFloat());
                                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.SunglassesVision.GetFloat());
                                break;
                            }
                            case CustomRoles.Madmate:
                            {
                                opt.SetVision(Options.MadmateHasImpostorVision.GetBool());
                                break;
                            }
                            case CustomRoles.Lovers when Lovers.GetPair(Lovers.PairIndexOf(player.PlayerId)).Count(x => x.IsAlive()) == 1 && Lovers.LoverDieConsequence.GetValue() == 2:
                            {
                                opt.SetFloat(FloatOptionNames.CrewLightMod, Main.DefaultCrewmateVision / 2f);
                                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Main.DefaultImpostorVision / 2f);
                                break;
                            }
                            case CustomRoles.Nimble when roleTypes == RoleTypes.Engineer:
                            {
                                AURoleOptions.EngineerCooldown = Nimble.NimbleCD.GetFloat();
                                AURoleOptions.EngineerInVentMaxTime = Nimble.NimbleInVentTime.GetFloat();
                                break;
                            }
                            case CustomRoles.Physicist when roleTypes == RoleTypes.Scientist:
                            {
                                AURoleOptions.ScientistCooldown = Physicist.PhysicistCD.GetFloat();
                                AURoleOptions.ScientistBatteryCharge = Physicist.PhysicistViewDuration.GetFloat();
                                break;
                            }
                            case CustomRoles.Finder when roleTypes == RoleTypes.Tracker:
                            {
                                AURoleOptions.TrackerCooldown = Finder.FinderCD.GetFloat();
                                AURoleOptions.TrackerDuration = Finder.FinderDuration.GetFloat();
                                AURoleOptions.TrackerDelay = Finder.FinderDelay.GetFloat();
                                break;
                            }
                            case CustomRoles.Noisy when roleTypes == RoleTypes.Noisemaker:
                            {
                                AURoleOptions.NoisemakerImpostorAlert = Noisy.NoisyImpostorAlert.GetBool();
                                AURoleOptions.NoisemakerAlertDuration = Noisy.NoisyAlertDuration.GetFloat();
                                break;
                            }
                            case CustomRoles.Examiner when roleTypes == RoleTypes.Detective:
                            {
                                AURoleOptions.DetectiveSuspectLimit = Examiner.ExaminerSuspectLimit.GetFloat();
                                break;
                            }
                        }
                    }

                    break;
                }
            }

            switch (player.GetCustomRoleTypes())
            {
                case CustomRoleTypes.Impostor:
                    AURoleOptions.ShapeshifterCooldown = Options.DefaultShapeshiftCooldown.GetFloat();
                    break;
            }

            switch (role)
            {
                case CustomRoles.PhantomEndKnot:
                    AURoleOptions.PhantomCooldown = ImpostorVanillaRoles.PhantomCooldown.GetFloat();
                    AURoleOptions.PhantomDuration = ImpostorVanillaRoles.PhantomDuration.GetFloat();
                    break;
                case CustomRoles.ShapeshifterEndKnot:
                    AURoleOptions.ShapeshifterCooldown = ImpostorVanillaRoles.ShapeshiftCD.GetFloat();
                    AURoleOptions.ShapeshifterDuration = ImpostorVanillaRoles.ShapeshiftDur.GetFloat();
                    break;
                case CustomRoles.EngineerEndKnot:
                    AURoleOptions.EngineerCooldown = CrewmateVanillaRoles.EngineerCD.GetFloat();
                    AURoleOptions.EngineerInVentMaxTime = CrewmateVanillaRoles.EngineerDur.GetFloat();
                    break;
                case CustomRoles.NoisemakerEndKnot:
                    AURoleOptions.NoisemakerImpostorAlert = CrewmateVanillaRoles.NoiseMakerImpostorAlert.GetBool();
                    AURoleOptions.NoisemakerAlertDuration = CrewmateVanillaRoles.NoisemakerAlertDuration.GetFloat();
                    break;
                case CustomRoles.ScientistEndKnot:
                    AURoleOptions.ScientistCooldown = CrewmateVanillaRoles.ScientistCD.GetFloat();
                    AURoleOptions.ScientistBatteryCharge = CrewmateVanillaRoles.ScientistDur.GetFloat();
                    break;
                case CustomRoles.TrackerEndKnot:
                    AURoleOptions.TrackerCooldown = CrewmateVanillaRoles.TrackerCooldown.GetFloat();
                    AURoleOptions.TrackerDuration = CrewmateVanillaRoles.TrackerDuration.GetFloat();
                    AURoleOptions.TrackerDelay = CrewmateVanillaRoles.TrackerDelay.GetFloat();
                    break;
                case CustomRoles.DetectiveEndKnot:
                    AURoleOptions.DetectiveSuspectLimit = CrewmateVanillaRoles.DetectiveSuspectLimit.GetFloat();
                    break;
            }

            // When impostor alert is off, and the player is a desync crewmate, set impostor alert as true
            if (role.IsDesyncRole() && role.IsCrewmate() && !CrewmateVanillaRoles.NoiseMakerImpostorAlert.GetBool())
                AURoleOptions.NoisemakerImpostorAlert = true;
            else
                AURoleOptions.NoisemakerImpostorAlert = CrewmateVanillaRoles.NoiseMakerImpostorAlert.GetBool();

            // A GhostNoiseSender is in play: force the vanilla Noisemaker death alert ON for everyone, so a
            // bugged victim that is desync-converted to a Noisemaker at kill time actually pings the location
            // for all players, independent of the host's Noisemaker role settings.
            if (GhostNoiseSender.AnyAssigned)
            {
                AURoleOptions.NoisemakerImpostorAlert = true;
                AURoleOptions.NoisemakerAlertDuration = GhostNoiseSender.AlertDurationValue;
            }

            try
            {
                if (Shifter.WasShifter.Contains(player.PlayerId) && role.IsImpostor()) opt.SetVision(true);
            }
            catch (Exception e) { Utils.ThrowException(e); }

            try { state.Role.ApplyGameOptions(opt, player.PlayerId); }
            catch (Exception e) { Utils.ThrowException(e); }

            if (player.Is(CustomRoles.Bloodlust) && Bloodlust.HasImpVision.GetBool()) opt.SetVision(true);

            if (!player.Is(CustomRoles.Focused) && Main.AllAlivePlayerControlsToList.Any(x => x.Is(CustomRoles.Bewilder) && !x.IsAlive() && x.GetRealKiller()?.PlayerId == player.PlayerId && !x.Is(CustomRoles.Hangman)))
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, Options.BewilderVision.GetFloat());
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.BewilderVision.GetFloat());
            }

            if ((Grenadier.GrenadierBlinding.Count > 0 &&
                 (role.IsImpostor() ||
                  (role.IsNeutral() && Options.GrenadierCanAffectNeutral.GetBool()))) ||
                (Grenadier.MadGrenadierBlinding.Count > 0 && !role.IsImpostorTeam() && !player.Is(CustomRoles.Madmate)))
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, Options.GrenadierCauseVision.GetFloat());
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Options.GrenadierCauseVision.GetFloat());
            }

            // EKN Wave 5: effect_give の "くらくする" (blind)。
            // 宣言型の読み取りフックなので世界の値を書き換えず、効果が消えれば次の SyncSettings で
            // 自然に元へ戻る (復元問題が構造的に無い)。実効値は固定 0.3 — Grenadier の既定値と同値だが、
            // ホストの Grenadier 設定を EKR に流し込まないよう定数で持つ (作者にも数値は開けない)。
            if (EkrManager.HasBlindEffect(player.PlayerId))
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, 0.3f);
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, 0.3f);
            }

            switch (role)
            {
                case CustomRoles.Alchemist when ((Alchemist)state.Role).VisionPotionActive:
                    opt.SetVision(false);

                    if (Utils.IsActive(SystemTypes.Electrical))
                        opt.SetFloat(FloatOptionNames.CrewLightMod, Alchemist.VisionOnLightsOut.GetFloat() * 5);
                    else
                        opt.SetFloat(FloatOptionNames.CrewLightMod, Alchemist.Vision.GetFloat());

                    break;
                case CustomRoles.Mayor when Mayor.MayorSeesVoteColorsWhenDoneTasks.GetBool() && player.GetTaskState().IsTaskFinished:
                    opt.SetBool(BoolOptionNames.AnonymousVotes, false);
                    break;
            }

            Farmer.OnAnyoneApplyGameOptions(opt, player);
            Siren.ApplyGameOptionsForOthers(opt, player.PlayerId);
            Chef.ApplyGameOptionsForOthers(opt, player.PlayerId);
            Negotiator.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Wizard.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Curser.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Auditor.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Clerk.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Spider.OnAnyoneApplyGameOptions(opt, player.PlayerId);
            Audience.AudienceInterventions.OnAnyoneApplyGameOptions(opt, player.PlayerId);

            if (Sprayer.LowerVisionList.Contains(player.PlayerId))
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, Sprayer.LoweredVision.GetFloat());
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Sprayer.LoweredVision.GetFloat());
            }

            if (Minion.BlindPlayers.Contains(player.PlayerId)) SetBlind();
            if (Slenderman.IsBlinded(player.PlayerId)) SetBlind();

            if (Sentinel.IsPatrolling(player.PlayerId))
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, Sentinel.LoweredVision.GetFloat());
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Sentinel.LoweredVision.GetFloat());
            }

            if (Beacon.IsAffectedPlayer(player.PlayerId))
            {
                opt.SetFloat(FloatOptionNames.CrewLightMod, Beacon.IncreasedVision);
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, Beacon.IncreasedVision);
            }

            Dazzler.SetDazzled(player, opt);
            Deathpact.SetDeathpactVision(player, opt);

            Spiritcaller.ReduceVision(opt, player);

            if (Randomizer.HasSuperVision(player)) SetMaxVision();
            else if (Randomizer.IsBlind(player)) SetBlind();

            bool energeticIncreaseSpeed = false, energeticDecreaseCooldown = false;

            if (state.SubRoles.Contains(CustomRoles.Energetic) || (Empress.Encouraged != null && Empress.Encouraged.Contains(player.PlayerId)))
            {
                if (player.CanUseKillButton())
                    energeticDecreaseCooldown = true;
                else
                    switch (roleTypes)
                {
                    case RoleTypes.Impostor:
                        energeticDecreaseCooldown = true;
                        break;
                    case RoleTypes.Scientist:
                        AURoleOptions.ScientistCooldown *= 0.75f;
                        break;
                    case RoleTypes.Engineer:
                        AURoleOptions.EngineerCooldown *= 0.75f;
                        break;
                    case RoleTypes.GuardianAngel:
                        AURoleOptions.GuardianAngelCooldown *= 0.75f;
                        break;
                    case RoleTypes.Shapeshifter:
                        AURoleOptions.ShapeshifterCooldown *= 0.75f;
                        break;
                    case RoleTypes.Phantom:
                        AURoleOptions.PhantomCooldown *= 0.75f;
                        break;
                    case RoleTypes.Tracker:
                        AURoleOptions.TrackerCooldown *= 0.75f;
                        break;
                    case RoleTypes.Detective:
                        AURoleOptions.DetectiveSuspectLimit *= 1.25f;
                        goto default;
                    case RoleTypes.CrewmateGhost:
                    case RoleTypes.ImpostorGhost:
                    case RoleTypes.SpiritGuide:
                        break;
                    default:
                        energeticIncreaseSpeed = true;
                        break;
                }
            }

            if (Magician.BlindPpl.ContainsKey(player.PlayerId))
                SetBlind();

            if (player.IsCrewmate() && Main.PlayerStates.Values.Any(s => s.Role is Adventurer { IsEnable: true } av && av.ActiveWeapons.Contains(Adventurer.Weapon.Lantern)))
                SetMaxVision();

            if (Chemist.Instances.Any(x => x.IsBlinding && player.PlayerId != x.ChemistPC.PlayerId))
                SetBlind();

            if (Changeling.ChangedRole.TryGetValue(player.PlayerId, out bool changed) && changed && roleTypes != RoleTypes.Shapeshifter)
            {
                AURoleOptions.ShapeshifterCooldown = 300f;
                AURoleOptions.ShapeshifterDuration = 1f;
            }

            if ((Options.UsePhantomBasis.GetBool() || role.AlwaysUsesPhantomBase()) && role.SimpleAbilityTrigger())
                AURoleOptions.PhantomDuration = 0.1f;

            // ===================================================================================================================

            // 鬼の体の差し替えで止まる間は、全員の視界を自分の周りだけまで狭める (元の視界によらず同じ半径)
            if (SeekerBody.IsDimmed(player.PlayerId) && !state.IsBlackOut)
            {
                opt.SetFloat(FloatOptionNames.CrewLightMod, SeekerBody.DimVision * SeekerBody.CrewLightCompensation());
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, SeekerBody.DimVision);
            }

            if (state.IsBlackOut)
                SetBlind();
            
            AURoleOptions.EngineerCooldown = Mathf.Max(0.01f, AURoleOptions.EngineerCooldown);

            if (Main.AllPlayerKillCooldown.TryGetValue(player.PlayerId, out float killCooldown))
            {
                if (KillCooldownStarter.TryGetSentOverride(player.PlayerId, out float sentOverride)) killCooldown = sentOverride;
                if (energeticDecreaseCooldown) killCooldown *= 0.75f;
                AURoleOptions.KillCooldown = Mathf.Max(0.01f, killCooldown);
            }

            if (Main.AllPlayerSpeed.TryGetValue(player.PlayerId, out float speed))
            {
                const float limit = 3f;
                if (energeticIncreaseSpeed) speed *= 1.25f;
                if (Mathf.Approximately(speed, 0f)) speed = Main.MinSpeed;
                
                if (Camouflage.IsCamouflage && Options.CommsCamouflageSetSameSpeed.GetBool())
                    speed = Main.RealOptionsData.GetFloat(FloatOptionNames.PlayerSpeedMod);
                
                AURoleOptions.PlayerSpeedMod = Mathf.Clamp(speed, -limit, limit);
            }

            state.TaskState.HasTasks = Utils.HasTasks(player.Data, false);
            if (Options.GhostCanSeeOtherVotes.GetBool() && !player.IsAlive()) opt.SetBool(BoolOptionNames.AnonymousVotes, false);
            if (Options.MadmateCanSeeOtherVotes.GetBool() && player.Is(CustomRoles.Madmate)) opt.SetBool(BoolOptionNames.AnonymousVotes, false);

            if (Options.AdditionalEmergencyCooldown.GetBool() &&
                Options.AdditionalEmergencyCooldownThreshold.GetInt() <= Utils.AllAlivePlayersCount)
            {
                opt.SetInt(
                    Int32OptionNames.EmergencyCooldown,
                    Options.AdditionalEmergencyCooldownTime.GetInt());
            }

            if (ClockStopper.IsActive)
            {
                int originalTime = opt.GetInt(Int32OptionNames.EmergencyCooldown);
                opt.SetInt(Int32OptionNames.EmergencyCooldown, ClockStopper.GetTotalTime(originalTime));
            }

            if (MeetingStates.FirstMeeting)
            {
                int originalTime = opt.GetInt(Int32OptionNames.EmergencyCooldown);
                opt.SetInt(Int32OptionNames.EmergencyCooldown, originalTime + 30);
            }

            if (Options.SyncButtonMode.GetBool() && Options.SyncedButtonCount.GetValue() <= Options.UsedButtonCount)
                opt.SetInt(Int32OptionNames.EmergencyCooldown, 3600);

            // PortalButton がボタンを持ち上げたら、元の場所のボタンはクールタイムで死んで見せる
            // (SyncButtonMode の「回数切れ」と同じ手)。実際の遮断は ReportDeadBodyPatch 側。
            if (PortalButton.RealButtonDisabled)
                opt.SetInt(Int32OptionNames.EmergencyCooldown, 3600);

            MeetingTimeManager.ApplyGameOptions(opt);

            // 視界の値が決まった後 (暗転・鬼の体の暗さより後) に、懐中電灯の半径のずれを足す
            Flashlight.ApplyGameOptions(player, opt);

            // 木槌ボタンを配ったプレイヤーはタスクゲート (JudgeRole.IsBlockedByTasks) を外す
            if (MeetingTargetPicker.IsHolder(player.PlayerId))
                opt.SetFloat(FloatOptionNames.JudgeTaskRequirementPercentage, 0f);

            AURoleOptions.ShapeshifterCooldown = Mathf.Max(1f, AURoleOptions.ShapeshifterCooldown);
            AURoleOptions.ProtectionDurationSeconds = 0f;
            AURoleOptions.ImpostorsCanSeeProtect = false;

            Logger.Info($"Updated settings for {player.GetNameWithRole()}: Crew Vision = {opt.GetFloat(FloatOptionNames.CrewLightMod):N2}, Impostor Vision = {opt.GetFloat(FloatOptionNames.ImpostorLightMod):N2}, Speed = {opt.GetFloat(FloatOptionNames.PlayerSpeedMod):N2}", "BuildGameOptions");

            return opt;

            void SetMaxVision()
            {
                opt.SetVision(true);
                opt.SetFloat(FloatOptionNames.CrewLightMod, 1.3f);
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, 1.3f);
            }

            void SetBlind()
            {
                opt.SetVision(false);
                opt.SetFloat(FloatOptionNames.CrewLightMod, 0f);
                opt.SetFloat(FloatOptionNames.ImpostorLightMod, 0f);
            }
        }
        catch (Exception e)
        {
            Logger.Error($"Error for {player.GetRealName()} ({player.GetCustomRole()}): {e}", "PlayerGameOptionsSender.BuildGameOptions");
            return BasedGameOptions;
        }
    }

    protected override bool AmValid()
    {
        return base.AmValid() && player && player.Data && !player.Data.Disconnected && Main.RealOptionsData != null;
    }
}
