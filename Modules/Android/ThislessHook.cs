// Based on https://github.com/haru03741-glitch/TownOfHost_L Modules/Platform/ThislessHook.cs (GPL-3.0)
#if ANDROID
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.Startup;

namespace EndKnot.Modules;

/// <summary>本編の関数を、this や引数を C# のオブジェクトに直さずに横取りするフック。</summary>
/// <remarks>
/// Android の本編は、this を使わない関数を直接呼ぶ所で、this をレジスタに入れずに呼ぶ (最適化で省かれる)。
/// Harmony のパッチの入口は、レジスタに残っていた値をオブジェクトとして読み、パッチの中身へ届く前に落ちる。
/// このフックは x0〜x7 をそのまま本編へ素通しし、戻り値のレジスタだけを触る。
/// 本編を呼び直す AddPostfix が使えるのは、小数や構造体を値で受けない関数だけ (それらは x0〜x7 では渡らない)。
/// </remarks>
internal static unsafe class ThislessHook
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint Native8(nint a0, nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7);

    /// <summary>本編の処理の後に呼ぶ。ret は戻り値のレジスタ (bool は下位 1 バイト)</summary>
    public delegate void Postfix(ref nint ret);

    // 呼び出し側の委譲と中継を回収させない
    private static readonly List<object> KeepAlive = [];

    /// <summary>本編の関数の後に postfix を呼ぶ</summary>
    public static void AddPostfix(MethodBase target, Postfix postfix)
    {
        Native8 original = null;

        Install(target, (a0, a1, a2, a3, a4, a5, a6, a7) =>
        {
            nint r = original(a0, a1, a2, a3, a4, a5, a6, a7);

            try { postfix(ref r); }
            catch (Exception e) { Utils.ThrowException(e); }

            return r;
        }, detour => original = detour.GenerateTrampoline<Native8>());
    }

    /// <summary>本編の関数を呼ばず、いつも null (0 / false) を返すようにする</summary>
    public static void ReturnNull(MethodBase target) => Install(target, static (_, _, _, _, _, _, _, _) => 0, null);

    private static void Install(MethodBase target, Native8 entry, Action<IDetour> beforeApply)
    {
        string name = $"{target?.DeclaringType?.Name}.{target?.Name}";

        try
        {
            FieldInfo field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(target);
            nint info = field == null ? 0 : (nint)field.GetValue(null);
            // Il2CppMethodInfo の先頭の欄が関数の番地
            nint fn = info == 0 ? 0 : *(nint*)info;

            if (fn == 0)
            {
                Logger.Error($"no native address: {name}", "ThislessHook");
                return;
            }

            IDetour detour = Il2CppInteropRuntime.Instance.DetourProvider.Create(fn, entry, false);
            KeepAlive.Add(entry);
            KeepAlive.Add(detour);
            beforeApply?.Invoke(detour);
            detour.Apply();
            Logger.Info($"hooked {name}", "ThislessHook");
        }
        catch (Exception e) { Logger.Error($"hook failed: {name}: {e}", "ThislessHook"); }
    }
}
#endif
