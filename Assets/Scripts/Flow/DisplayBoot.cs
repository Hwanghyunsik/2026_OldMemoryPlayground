using UnityEngine;

namespace Shinmyeong.Flow
{
    /// 빌드는 항상 1920×1080 전체 화면으로 시작한다.
    /// Unity 는 지난 실행의 창 모드·해상도를 레지스트리에 저장해 Player 설정보다 먼저 쓰므로,
    /// 한 번이라도 창 모드로 돌린 PC 는 계속 창으로 뜬다 — 시작할 때 덮어써서 막는다.
    /// 개발용: 실행 인자 `-windowed` 를 주면 건드리지 않는다(창 모드 확인용).
    static class DisplayBoot
    {
#if !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Apply()
        {
            if (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-windowed") >= 0) return;
            Screen.SetResolution(1920, 1080, FullScreenMode.FullScreenWindow);
        }
#endif
    }
}
