// The Google sign-in part is based on https://github.com/haru03741-glitch/More-Roles-Plus src/Platform/ItchLogin.cs (GPL-3.0)
#if ANDROID
using System;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Epic.OnlineServices;
using Il2CppInterop.Runtime;
using Connect = Epic.OnlineServices.Connect;

namespace EndKnot.Modules.Android
{
    internal static class ItchLogin
    {
        public const string KeyFileName = "EndKnot.ItchApiKey.txt";
        private const int MaxAttempts = 3; // EOSManager は失敗ごとに LoginWithCorrectPlatformImpl を呼び直す → 3 回でバニラ (Google→ゲスト) へ譲る
        private static int attempts;
        private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("EndKnot.ItchLogin");

        public const string TokenEnv = "ENDKNOT_ITCH_TOKEN";
        public const string FailedMarkerName = "EndKnot.ItchApiKey.failed";
        private static bool keyFromEnvironment;

        // ランチャーが Among Us のアカウントのサイトの Google ログインで受け取った Google の ID トークン (1 時間で切れる)。
        // 公式サーバーは itch.io のログインを通さないことがあるので、こちらがあれば先に使う。
        // 失敗が続いたら itch.io → 本編の流れへ譲る。名前はランチャーの GoogleAuth と揃える
        private const string GoogleTokenEnv = "ENDKNOT_GOOGLE_ID_TOKEN";
        // ゲームの途中でログインし直した時の受け渡し (ランチャーの非公開の領域・1 時間で切れるトークンだけ)
        private const string GoogleLiveFileName = "EndKnot.GoogleIdToken.live";
        // ランチャーが見張っている依頼のファイル (ゲームからはランチャーのクラスもリンクも呼べないので、書いて知らせる)
        private const string GoogleSignInRequestName = "EndKnot.GoogleSignIn.request";
        private static int googleAttempts;
        private static long googleExp;      // 今のログインに使った Google のトークンの期限 (UNIX 秒・0 = Google で入っていない)
        private static long googlePrompted; // 知らせを出した時の googleExp (同じ期限で何度も出さない)
        private static DateTime liveStamp;
        private static float nextCheck;
        private static bool loginFinished;  // 本編の最初のログインが終わった (それまでは本編の流れに任せ、入れ直さない)

        private static long NowSec => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // ID トークン (JWT) の中身の exp だけを読む。署名は Epic が確かめるのでここでは見ない
        private static long TokenExp(string token)
        {
            try
            {
                string[] parts = token.Split('.');
                if (parts.Length != 3) return 0;
                string b = parts[1].Replace('-', '+').Replace('_', '/');
                b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
                using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(b));
                return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out long v) ? v : 0;
            }
            catch { return 0; }
        }

        private static string LivePath => string.IsNullOrEmpty(PrivateDir) ? null : Path.Combine(PrivateDir, GoogleLiveFileName);

        private static DateTime LiveStampNow()
        {
            string path = LivePath;
            return path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        }

        private static string ReadLive()
        {
            try
            {
                string path = LivePath;
                return path != null && File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            }
            catch { return null; }
        }

        // 環境変数 (起動の時) と途中の受け渡しのうち、期限の遅い方。切れかけ (60 秒未満) は使わない
        private static string ReadGoogleToken(out long exp)
        {
            string best = null;
            exp = 0;

            foreach (string t in new[] { Environment.GetEnvironmentVariable(GoogleTokenEnv), ReadLive() })
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                long e = TokenExp(t.Trim());
                if (e <= exp) continue;
                exp = e;
                best = t.Trim();
            }

            if (best != null && exp - NowSec >= 60) return best;
            exp = 0;
            return null;
        }

        // メニューの LateUpdate から。5 秒に 1 回だけ見る
        private static void Tick()
        {
            if (!loginFinished || UnityEngine.Time.unscaledTime < nextCheck) return;
            nextCheck = UnityEngine.Time.unscaledTime + 5f;

            DateTime stamp = LiveStampNow();

            if (stamp != liveStamp)
            {
                liveStamp = stamp;
                ReadGoogleToken(out long exp);

                if (exp > googleExp + 60)
                {
                    // 本編は 1 時間でログインが切れても入れ直さないので、新しいトークンで本編のログインをもう一度走らせる
                    Log.LogMessage("[GoogleLogin] fresh token arrived, signing in again");
                    googleAttempts = 0;
                    if (EOSManager.InstanceExists) EOSManager.Instance.LoginWithCorrectPlatform();
                    return;
                }
            }

            if (googleExp == 0) return; // Google で入っていない (itch.io・ゲスト) 時は期限を知らせない
            long left = googleExp - NowSec;
            if (left > 300 || googlePrompted == googleExp || !ModUpdater.CanShowPopup) return;
            googlePrompted = googleExp;
            Log.LogMessage($"[GoogleLogin] sign-in expires in {left} s, asking to sign in again");
            ModUpdater.ShowPopupWithTwoButtons(Translator.GetString(left > 0 ? "GoogleLogin.Expiring" : "GoogleLogin.Expired"), Translator.GetString("GoogleLogin.SignIn"), Translator.GetString("GoogleLogin.Later"), onClickOnFirstButton: RequestSignIn);
        }

        private static void RequestSignIn()
        {
            try
            {
                if (string.IsNullOrEmpty(PrivateDir)) return;
                string path = Path.Combine(PrivateDir, GoogleSignInRequestName);
                File.WriteAllText(path + ".tmp", "1");
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) { Log.LogWarning("[GoogleLogin] could not ask for a sign-in: " + e.Message); }
        }

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class MenuPatch
        {
            public static void Postfix() => googlePrompted = 0;
        }

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.LateUpdate))]
        private static class MenuTickPatch
        {
            public static void Postfix() => Tick();
        }

        // The launcher keeps the token encrypted (Android Keystore) and hands it to this process through an
        // environment variable just before the runtime starts. A plaintext file is only read for launchers
        // older than that scheme, or a key placed by hand for development; it is never written or copied here.
        private static string PrivateDir => Environment.GetEnvironmentVariable("FUSION_APP_DATA_DIR");

        private static string ResolvePlaintextPath()
        {
            var privateDir = PrivateDir;
            var privatePath = string.IsNullOrEmpty(privateDir) ? null : Path.Combine(privateDir, KeyFileName);
            if (privatePath != null && File.Exists(privatePath)) return privatePath;
            var legacyPath = Path.Combine(Paths.ConfigPath, KeyFileName);
            return File.Exists(legacyPath) ? legacyPath : privatePath ?? legacyPath;
        }

        // Tells the launcher the stored token keeps being rejected so it signs the account out and stops
        // launching straight into the game; the player signs in again from the launcher.
        private static void MarkKeyFailed()
        {
            try
            {
                if (keyFromEnvironment)
                {
                    var privateDir = PrivateDir;
                    if (string.IsNullOrEmpty(privateDir)) { Log.LogWarning("[ItchLogin] token rejected but FUSION_APP_DATA_DIR is unset; the launcher will keep offering it"); return; }
                    Directory.CreateDirectory(privateDir);
                    File.WriteAllText(Path.Combine(privateDir, FailedMarkerName), "rejected" + Environment.NewLine);
                    Environment.SetEnvironmentVariable(TokenEnv, null);
                    Log.LogWarning("[ItchLogin] token rejected; failure marker written for the launcher");
                    return;
                }
                var path = ResolvePlaintextPath();
                if (path == null || !File.Exists(path)) return;
                var failed = path + ".failed";
                if (File.Exists(failed)) File.Delete(failed);
                File.Move(path, failed);
                Log.LogWarning("[ItchLogin] key file set aside as " + Path.GetFileName(failed));
            }
            catch (Exception e) { Log.LogWarning("[ItchLogin] could not report the rejected key: " + e.Message); }
        }

        public static string ReadKey()
        {
            try
            {
                var fromEnv = Environment.GetEnvironmentVariable(TokenEnv);
                if (!string.IsNullOrWhiteSpace(fromEnv))
                {
                    keyFromEnvironment = true;
                    var env = fromEnv.Trim();
                    Log.LogMessage("[ItchLogin] token from launcher environment, length=" + env.Length);
                    return env;
                }
                keyFromEnvironment = false;
                var path = ResolvePlaintextPath();
                if (path == null || !File.Exists(path)) { Log.LogWarning("[ItchLogin] no token in environment and no key file: " + path); return null; }
                var key = File.ReadAllText(path).Trim().Trim((char)0xFEFF);
                Log.LogMessage("[ItchLogin] key file found, length=" + key.Length);
                return key.Length == 0 ? null : key;
            }
            catch (Exception e) { Log.LogError("[ItchLogin] key read failed: " + e.Message); return null; }
        }

        private static unsafe void InvokeConnectLogin(Connect.ConnectInterface connect, Connect.LoginOptions opts, Connect.OnLoginCallback cb)
        {
            var fi = typeof(Connect.ConnectInterface).GetField("NativeMethodInfoPtr_Login_Public_Void_byref_LoginOptions_Object_OnLoginCallback_0", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (fi == null) throw new InvalidOperationException("Connect.Login native method pointer not found in interop (EOS SDK / interop version mismatch)");
            var method = (IntPtr)fi.GetValue(null);
            IntPtr* args = stackalloc IntPtr[3];
            args[0] = IL2CPP.il2cpp_object_unbox(IL2CPP.Il2CppObjectBaseToPtrNotNull(opts));
            args[1] = IntPtr.Zero;
            args[2] = IL2CPP.Il2CppObjectBaseToPtr(cb);
            IntPtr exc = IntPtr.Zero;
            IL2CPP.il2cpp_runtime_invoke(method, IL2CPP.Il2CppObjectBaseToPtrNotNull(connect), (void**)args, ref exc);
            Il2CppInterop.Runtime.Il2CppException.RaiseExceptionIfNecessary(exc);
        }

        private static void Login(EOSManager eos, Connect.OnLoginCallback callback, string token, ExternalCredentialType type)
        {
            // Il2CppSystem.Nullable<T>(T) は interop の boxed 値型 (class 扱い) で参照ブランチに落ちて中身を壊すため、
            // value/hasValue のフィールド直書きで組む (value setter は boxed 値型を CopyBlock する)。
            // Nullable<T>.value / Value の getter も値型 T を二重 box して壊れたオブジェクトを返す (実機 SIGBUS) ので読み戻さない
            var cred = new Connect.Credentials();
            cred._Token_k__BackingField = new Utf8String(token);
            cred._Type_k__BackingField = type;
            var nullable = new Il2CppSystem.Nullable<Connect.Credentials>();
            nullable.value = cred;
            nullable.hasValue = true;
            var opts = new Connect.LoginOptions();
            opts._Credentials_k__BackingField = nullable;

            if (type == ExternalCredentialType.GoogleIdToken)
            {
                // Google の ID トークンでは表示名が要る。アカウントを作る時の仮の名前で、遊ぶ時の名前とは別
                var info = new Connect.UserLoginInfo();
                info._DisplayName_k__BackingField = new Utf8String("Player");
                var infoNullable = new Il2CppSystem.Nullable<Connect.UserLoginInfo>();
                infoNullable.value = info;
                infoNullable.hasValue = true;
                opts._UserLoginInfo_k__BackingField = infoNullable;
            }

            // interop の ConnectInterface.Login(ref LoginOptions) は boxed 構造体を unbox せずヘッダのポインタを渡す (実機で UserLoginInfo 側が
            // ゴミ判定され SIGSEGV)。unbox した値ポインタで il2cpp_runtime_invoke を直接呼ぶ
            InvokeConnectLogin(eos.PlatformInterface.GetConnectInterface(), opts, callback);
        }

        [HarmonyPatch(typeof(EOSManager), nameof(EOSManager.LoginWithCorrectPlatformImpl))]
        internal static class LoginPatch
        {
            public static bool Prefix(EOSManager __instance, [HarmonyArgument(0)] Connect.OnLoginCallback successCallbackIn)
            {
                string google = ReadGoogleToken(out long exp);

                if (google != null && ++googleAttempts <= MaxAttempts)
                {
                    try
                    {
                        Login(__instance, successCallbackIn, google, ExternalCredentialType.GoogleIdToken);
                        googleExp = exp;
                        liveStamp = LiveStampNow();
                        Log.LogMessage($"[GoogleLogin] Connect.Login(GoogleIdToken) issued ({exp - NowSec} s left)");
                        return false;
                    }
                    catch (Exception e) { Log.LogError("[GoogleLogin] Connect.Login threw, trying itch.io: " + e); }
                }

                googleExp = 0;
                var key = ReadKey();
                if (key == null) { Log.LogWarning("[ItchLogin] no key → vanilla (Google) path"); return true; }
                if (++attempts > MaxAttempts) { Log.LogWarning("[ItchLogin] itch login failed " + MaxAttempts + " times → vanilla path (guest)"); MarkKeyFailed(); return true; }
                try
                {
                    Login(__instance, successCallbackIn, key, ExternalCredentialType.ItchioKey);
                    Log.LogMessage("[ItchLogin] Connect.Login(ItchioKey) issued");
                    return false;
                }
                catch (Exception e) { Log.LogError("[ItchLogin] Connect.Login threw, falling back: " + e); return true; }
            }
        }

        [HarmonyPatch(typeof(EOSManager), nameof(EOSManager.EndFinalPartsOfLoginFlowFullAccount))]
        internal static class FullAccountPatch
        {
            public static void Postfix() { attempts = 0; googleAttempts = 0; loginFinished = true; Log.LogMessage("[ItchLogin] FULL account login"); }
        }

        [HarmonyPatch(typeof(EOSManager), nameof(EOSManager.EndFinalPartsOfLoginFlowTempAccount))]
        internal static class TempAccountPatch
        {
            public static void Postfix() { loginFinished = true; Log.LogWarning("[ItchLogin] TEMP (guest) account login"); }
        }

        // EOSConnectPlatformLoginCallback(ref LoginCallbackInfo) は ref 構造体引数なので Harmony パッチ不可 (引数無し Postfix でも実機 SIGSEGV)
        // ゲームはランチャーのプロセス内で動くため、広告 SDK はランチャーのパッケージ名を bundleId として
        // ゲームの app key と一緒に送ってしまう (実測)。app key に登録されていないアプリからの広告トラフィックに
        // なるので、Android 版では SDK を初期化せず、報酬広告の入口も出さない。
        [HarmonyPatch(typeof(AdsManager), nameof(AdsManager.InitLevelPlay))]
        internal static class AdsManagerInitPatch
        {
            public static bool Prefix()
            {
                Log.LogMessage("[Ads] LevelPlay init skipped");
                return false;
            }
        }

        [HarmonyPatch(typeof(AdsMenu), nameof(AdsMenu.OnEnable))]
        internal static class AdsMenuPatch
        {
            public static void Postfix(AdsMenu __instance)
            {
                if (__instance.adButton != null) __instance.adButton.SetActive(false);
                // 初期化を待つ間の読み込み表示も、初期化が来ないので出したままにしない。
                if (__instance.loadingObject != null) __instance.loadingObject.SetActive(false);
                Log.LogMessage("[Ads] AdsMenu.OnEnable adButton hidden=" + (__instance.adButton != null) + " ShowAdsScreen=" + AmongUs.Data.Legacy.LegacySaveManager.ShowAdsScreen);
            }
        }

        [HarmonyPatch(typeof(AdsMenu), nameof(AdsMenu.ClickAdButton))]
        internal static class AdsMenuClickPatch
        {
            public static bool Prefix() => false;
        }

        // 準備の通知がどんな結果で届いても adButton は隠したままにする。
        [HarmonyPatch(typeof(AdsMenu), nameof(AdsMenu.AdReadyCallback))]
        internal static class AdsMenuReadyPatch
        {
            public static void Postfix(AdsMenu __instance)
            {
                if (__instance.adButton != null) __instance.adButton.SetActive(false);
            }
        }

        // 広告 SDK が「ロード済みだが表示不可」(日次上限などの capping) を返した時、vanilla は rewardedAd を null にした直後に
        // もう一度 rewardedAd.IsAdReady() を呼んで NRE になり、AdsMenu の waitingAdResponse が戻らずボタンが押せなくなる。
        // vanilla が意図していた通り adMenuCallbak(false) を届けて原本を飛ばす。ready な場合は原本に任せる。
        [HarmonyPatch(typeof(AdsManager), nameof(AdsManager.RewardedOnAdLoadedEvent))]
        internal static class AdsManagerLoadedPatch
        {
            public static bool Prefix(AdsManager __instance)
            {
                // 原本は冒頭で rewardedAd を無条件に参照するので、null の時に原本へ戻しても同じ NRE になる。
                // 正常にロード済みの時だけ原本へ任せ、それ以外 (null / not ready) は全部こちらで失敗として畳む。
                try
                {
                    var ad = __instance.rewardedAd;
                    if (ad != null && ad.IsAdReady()) return true;
                }
                catch (Exception e) { Log.LogError("[Ads] RewardedOnAdLoadedEvent prefix: IsAdReady threw, falling back: " + e); return true; }

                try
                {
                    __instance.rewardedAd = null;
                    Log.LogWarning("[Ads] rewarded ad loaded but not ready (SDK capping / pacing) — reporting failure to AdsMenu");
                    __instance.adMenuCallbak?.Invoke(false);
                }
                catch (Exception e) { Log.LogError("[Ads] RewardedOnAdLoadedEvent prefix: failure callback threw: " + e); }

                // rewardedAd を消した後は原本に戻せない (戻すと NRE) ので、例外の有無にかかわらず原本は飛ばす。
                return false;
            }
        }
    }
}
#endif
