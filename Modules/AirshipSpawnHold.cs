using UnityEngine;

namespace EndKnot.Modules;

/// <summary>
/// エアシップで、生きている人が全員湧き位置を選び終えるまで、会議の始まりを待たせる (ホストのみ)。
/// </summary>
/// <remarks>
/// MOD なしのクライアントは、湧き位置を選ぶ画面 (制限 10 秒) の途中に会議が始まると、選び終えるまで会議の画面に入れず、
/// 選んだ後も会議の画面にタスクの一覧やスティックが重なったまま残る。
/// 選び終えた印は、選んだ場所への SnapTo (RandomSpawn が HasSpawned に足す)。届かない人がいても上限で会議を通す。
/// </remarks>
internal static class AirshipSpawnHold
{
    // 選ぶ画面の 10 秒に、クライアントのイントロや追放の画面がホストより遅く終わる分を足した上限
    private const float MaxSeconds = 15f;

    // クライアントは SnapTo を送ってから選ぶ画面を閉じる
    private const float CloseSeconds = 1f;

    private static float Deadline;
    private static float LastSpawnAt;

    /// <summary>湧き位置を選ぶ画面が出る時 (イントロ明けと追放の画面の後) に呼ぶ</summary>
    public static void Begin()
    {
        Deadline = AmongUsClient.Instance.AmHost && Main.CurrentMap == MapNames.Airship ? Time.realtimeSinceStartup + MaxSeconds : 0f;
        LastSpawnAt = 0f;
    }

    public static void NoteSpawn() => LastSpawnAt = Time.realtimeSinceStartup;

    public static void Reset() => Deadline = 0f;

    public static bool IsHolding
    {
        get
        {
            if (Deadline == 0f) return false;

            float now = Time.realtimeSinceStartup;

            if (now < Deadline)
            {
                if (now - LastSpawnAt < CloseSeconds) return true;

                foreach (PlayerControl pc in Main.EnumerateAlivePlayerControls())
                {
                    if (!pc.AmOwner && pc.Data && !pc.Data.Disconnected && !RandomSpawn.CustomNetworkTransformHandleRpcPatch.HasSpawned.Contains(pc.PlayerId))
                        return true;
                }
            }

            Deadline = 0f;
            return false;
        }
    }
}
