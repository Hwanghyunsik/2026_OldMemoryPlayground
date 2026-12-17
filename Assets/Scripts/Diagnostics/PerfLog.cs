using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using Shinmyeong.Flow;
using Shinmyeong.Tracking;

namespace Shinmyeong.Diagnostics
{
    /// 사업계획서 성능지표(Assets/Planning/성능지표.png · 07 문서 1-6) 측정 로그.
    ///
    ///   인터랙션 성공률 90% 이상 · 인터랙션 반응속도 200ms 이하 · 위치/동작 판정 오차율 5% 이하
    ///
    /// 이 값은 **시스템 인식·처리 성능**이다 — 사용자 정답률·게임 수행 기록(PlayRecord)과 섞지 않는다(1-6).
    /// 화면에는 아무것도 표시하지 않는다. 실행 1회마다 파일 2개를 남긴다:
    ///
    ///   perf_<시작시각>.csv          — 판정 이벤트 원본 + 10초 단위 반응속도 구간 행
    ///   perf_<시작시각>_summary.txt  — 목표치 대비 집계 (10초마다 덮어씀 · 종료 시 최종)
    ///
    /// 저장 위치(LogDir): 빌드 = 실행 파일 폴더의 `log` · 에디터 = persistentDataPath/PerfLog
    ///
    /// 판정 3종(dwell · pull · arrival)이 「시작 → 완료/중단」을 알린다. 모듈은 합치지 않고 기록 창구만 공유한다.
    public static class PerfLog
    {
        public const float TargetSuccessRatePct = 90f;
        public const float TargetResponseMs = 200f;
        public const float TargetJudgeErrorPct = 5f;

        public const string Dwell = "dwell";
        public const string Pull = "pull";
        public const string Arrival = "arrival";

        const float IntervalSeconds = 10f;
        const int HistMaxMs = 1000;
        const string Header = "time,elapsed_s,screen,input,kind,phase,target,x,y,duration_ms,response_ms,response_max_ms,samples,fps";

        class KindStat
        {
            /// Done: 판정 확정 · Lost: 진행 중 추적이 끊겨 중단(시스템 원인) · Left: 사용자가 벗어나 중단(집계 제외)
            public int Begun, Done, Lost, Left;
            public int RespCount, RespWithin;
            public double RespSum;
            public float RespMax;
        }

        static StreamWriter _csv;
        static string _csvPath;
        static string _summaryPath;
        static DateTime _startedAt;

        static readonly Dictionary<string, double> _open = new Dictionary<string, double>();
        static readonly Dictionary<string, KindStat> _stats = new Dictionary<string, KindStat>();
        static readonly int[] _hist = new int[HistMaxMs + 1];
        static long _pipeCount, _pipeWithin;
        static double _pipeSum;
        static float _pipeMax;
        static int _mouseEvents;

        static int _ivCount, _ivFrames;
        static double _ivSum;
        static float _ivMax, _ivTime;

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            Close();
            _open.Clear();
            _stats.Clear();
            Array.Clear(_hist, 0, _hist.Length);
            _pipeCount = _pipeWithin = 0;
            _pipeSum = 0;
            _pipeMax = 0f;
            _mouseEvents = 0;
            _trackTotal = _trackBad = 0;
            _recent.Clear();
            ResetInterval();
            _lastPipeMs = _lastIvAvg = _lastIvMax = -1f;

            _startedAt = DateTime.Now;
            string fallback = Path.Combine(Application.persistentDataPath, "PerfLog");
            if (!Open(LogDir) && (LogDir == fallback || !Open(fallback)))
            {
                Debug.LogWarning("[PerfLog] 로그 파일을 만들지 못했습니다 — 측정 없이 진행");
                return;
            }

            var go = new GameObject("PerfLogRunner") { hideFlags = HideFlags.HideInHierarchy };
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<PerfLogRunner>();
            Debug.Log($"[PerfLog] 성능지표 로그: {_csvPath}");
        }

        /// 빌드: 실행 파일 폴더의 `log` (사용자 결정 2026-12-15) · 에디터: persistentDataPath/PerfLog.
        /// 빌드에서 그 폴더에 쓸 수 없으면(쓰기 권한 없는 설치 위치) persistentDataPath/PerfLog 로 대신한다
        public static string LogDir => Application.isEditor
            ? Path.Combine(Application.persistentDataPath, "PerfLog")
            : Path.Combine(Path.GetDirectoryName(Application.dataPath), "log");

        static bool Open(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string stamp = _startedAt.ToString("yyyyMMdd_HHmmss", Inv);
                _csvPath = Path.Combine(dir, $"perf_{stamp}.csv");
                _summaryPath = Path.Combine(dir, $"perf_{stamp}_summary.txt");
                _csv = new StreamWriter(_csvPath, false, new UTF8Encoding(true)); // BOM — 엑셀에서 한글 깨짐 방지
                _csv.WriteLine(Header);
                _csv.Flush();
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PerfLog] {dir} 에 로그를 만들 수 없습니다: {e.Message}");
                _csv = null;
                _summaryPath = null;
                return false;
            }
        }

        // ---- 판정기가 부르는 창구 ----

        /// 판정 시작 — 시스템이 인터랙션 시도를 인식한 시점 (dwell 대상 진입 · 당기기 무장 · 발판 영역 진입).
        /// key 는 같은 kind 안에서 동시에 진행될 수 있는 시도를 구분한다 (손 구분 등)
        public static void Begin(string kind, string key, string target, Vector2 pos01)
        {
            if (_csv == null)
                return;
            _open[kind + "/" + key] = Time.realtimeSinceStartupAsDouble;
            if (IsCamera())
                Stat(kind).Begun++;
            WriteEvent(kind, "start", target, pos01, -1f, -1f);
        }

        /// 판정 종료 — completed: 판정 확정(완료) / false: 확정 전 중단.
        /// trackingLost: 중단 원인이 추적 끊김(시스템)인가 — false 면 사용자가 스스로 벗어난 것이라 성공률에 넣지 않는다.
        /// 사용자가 무엇을 맞혔는지는 여기서 다루지 않는다(07 문서 1-6). 시작 없이 온 중단은 무시한다
        public static void End(string kind, string key, bool completed, string target, Vector2 pos01, bool trackingLost = false)
        {
            if (_csv == null)
                return;
            string k = kind + "/" + key;
            bool opened = _open.TryGetValue(k, out double startedAt);
            if (!opened && !completed)
                return;
            _open.Remove(k);

            double now = Time.realtimeSinceStartupAsDouble;
            float durationMs = opened ? (float)((now - startedAt) * 1000.0) : -1f;
            float responseMs = -1f;
            bool camera = IsCamera();

            if (camera)
            {
                var stat = Stat(kind);
                if (completed)
                {
                    stat.Done++;
                    // 판정을 확정시킨 입력 프레임의 취득 시각 → 판정 확정 시각
                    double capture = BodyTrackingService.Instance.LatestFrame.CaptureTime;
                    if (capture > 0)
                    {
                        responseMs = (float)((now - capture) * 1000.0);
                        stat.RespCount++;
                        stat.RespSum += responseMs;
                        stat.RespMax = Mathf.Max(stat.RespMax, responseMs);
                        if (responseMs <= TargetResponseMs)
                            stat.RespWithin++;
                    }
                }
                else if (trackingLost)
                    stat.Lost++;
                else
                    stat.Left++;
            }
            else
                _mouseEvents++;

            WriteEvent(kind, completed ? "done" : trackingLost ? "lost" : "stop", target, pos01, durationMs, responseMs);
        }

        // 위치 판정 샘플 — 추적 중인 손 위치 샘플 1개마다 호출. bad: 이상치로 버렸거나 신뢰도 하락으로 위치를 갱신하지 못함
        static long _trackTotal, _trackBad;

        public static void TrackSample(bool bad)
        {
            if (_csv == null || !IsCamera())
                return;
            _trackTotal++;
            if (bad)
                _trackBad++;
        }

        static string Pct(long part, long whole) => whole > 0 ? (100.0 * part / whole).ToString("0.0", Inv) + "%" : "-";

        static void Totals(out int done, out int attempts)
        {
            done = attempts = 0;
            foreach (var kind in new[] { Dwell, Pull, Arrival })
            {
                var s = Stat(kind);
                done += s.Done;
                attempts += s.Done + s.Lost;
            }
        }

        /// 새 추론 프레임이 트래킹에 반영된 시점마다 호출 — 입력 프레임 취득 → 포즈 추정 → 커서·판정 입력 갱신까지의 지연.
        /// 마우스(Mock)는 취득 시각이 없어(0) 집계하지 않는다
        public static void PipelineSample(double captureTime)
        {
            if (_csv == null || captureTime <= 0)
                return;
            float ms = (float)((Time.realtimeSinceStartupAsDouble - captureTime) * 1000.0);
            if (ms < 0f)
                return;
            _pipeCount++;
            _pipeSum += ms;
            _pipeMax = Mathf.Max(_pipeMax, ms);
            if (ms <= TargetResponseMs)
                _pipeWithin++;
            _hist[Mathf.Clamp(Mathf.RoundToInt(ms), 0, HistMaxMs)]++;
            _lastPipeMs = ms;

            _ivCount++;
            _ivSum += ms;
            _ivMax = Mathf.Max(_ivMax, ms);
        }

        // ---- 내부 ----

        internal static void Tick(float unscaledDt)
        {
            if (_csv == null)
                return;
            _ivFrames++;
            _ivTime += unscaledDt;
            if (_ivTime < IntervalSeconds)
                return;

            try
            {
                if (_ivCount > 0)
                {
                    WriteRow("pipeline", "interval", "", "", "", "",
                        F1((float)(_ivSum / _ivCount)), F1(_ivMax), _ivCount.ToString(Inv), F1(_ivFrames / _ivTime));
                }
                _csv.Flush();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PerfLog] 기록 중단: {e.Message}");
                _csv = null;
                return;
            }
            ResetInterval();
            WriteSummary();
        }

        internal static void Close()
        {
            if (_csv == null)
                return;
            try
            {
                _csv.Flush();
                _csv.Dispose();
            }
            catch { }
            _csv = null;
            WriteSummary();
        }

        // ---- 실시간 표시 — 카메라 디버그 오버레이(TrackingDebugView · F1)가 켜져 있을 때 그 아래에 그린다 ----

        const int RecentMax = 5;
        static readonly List<string> _recent = new List<string>();
        static float _lastPipeMs = -1f, _lastIvAvg = -1f, _lastIvMax = -1f;

        /// F1 오버레이 아래에 표시할 텍스트 — 지표 3줄만 (자세한 내용은 요약 파일·csv)
        public static string LiveText()
        {
            if (_csv == null)
                return "[성능지표] 로그 꺼짐";
            Totals(out int done, out int attempts);
            string resp = _pipeCount > 0 ? $"{_pipeSum / _pipeCount:0}ms" : "-";
            return "[성능지표]\n"
                + $"성공률 {Pct(done, attempts)}  (목표 {TargetSuccessRatePct:0}% 이상)\n"
                + $"반응속도 {resp}  (목표 {TargetResponseMs:0}ms 이하)\n"
                + $"판정 오차율 {Pct(_trackBad, _trackTotal)}  (목표 {TargetJudgeErrorPct:0}% 이하)";
        }

        static void ResetInterval()
        {
            if (_ivCount > 0)
            {
                _lastIvAvg = (float)(_ivSum / _ivCount);
                _lastIvMax = _ivMax;
            }
            _ivCount = _ivFrames = 0;
            _ivSum = 0;
            _ivMax = _ivTime = 0f;
        }

        static KindStat Stat(string kind)
        {
            if (!_stats.TryGetValue(kind, out var stat))
                _stats[kind] = stat = new KindStat();
            return stat;
        }

        static bool IsCamera()
        {
            var svc = BodyTrackingService.Instance;
            return svc != null && svc.ActiveProvider != null && !(svc.ActiveProvider is MockPoseProvider);
        }

        static string InputLabel()
        {
            var svc = BodyTrackingService.Instance;
            if (svc == null || svc.ActiveProvider == null)
                return "none";
            return svc.ActiveProvider is MockPoseProvider ? "mouse" : "camera";
        }

        static void WriteEvent(string kind, string phase, string target, Vector2 pos01, float durationMs, float responseMs)
        {
            _recent.Add($"{DateTime.Now:HH:mm:ss.fff}  {InputLabel(),-6} {kind,-8} {phase,-5} {target}"
                + (durationMs >= 0f ? $"   소요 {durationMs:0}ms" : "")
                + (responseMs >= 0f ? $"   반응 {responseMs:0.0}ms" : ""));
            if (_recent.Count > RecentMax)
                _recent.RemoveAt(0);

            try
            {
                float dt = Time.unscaledDeltaTime;
                WriteRow(kind, phase, target, F3(pos01.x), F3(pos01.y),
                    durationMs >= 0f ? F1(durationMs) : "",
                    responseMs >= 0f ? F1(responseMs) : "", "", "",
                    dt > 0f ? F1(1f / dt) : "");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PerfLog] 기록 중단: {e.Message}");
                _csv = null;
            }
        }

        static void WriteRow(string kind, string phase, string target, string x, string y,
            string durationMs, string responseMs, string responseMaxMs, string samples, string fps)
        {
            string screen = FlowManager.Instance != null ? FlowManager.Instance.CurrentId.ToString() : "";
            _csv.WriteLine(string.Join(",",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv),
                Time.realtimeSinceStartupAsDouble.ToString("0.000", Inv),
                screen, InputLabel(), kind, phase, Csv(target), x, y,
                durationMs, responseMs, responseMaxMs, samples, fps));
        }

        static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        static string F1(float v) => v.ToString("0.0", Inv);
        static string F3(float v) => v.ToString("0.000", Inv);

        static float Percentile(float p)
        {
            if (_pipeCount == 0)
                return 0f;
            long threshold = (long)Math.Ceiling(_pipeCount * p);
            long acc = 0;
            for (int i = 0; i <= HistMaxMs; i++)
            {
                acc += _hist[i];
                if (acc >= threshold)
                    return i;
            }
            return HistMaxMs;
        }

        static string Verdict(bool hasData, bool ok) => !hasData ? "측정값 없음" : ok ? "충족" : "미충족";

        static void WriteSummary()
        {
            if (string.IsNullOrEmpty(_summaryPath))
                return;
            try
            {
                Totals(out int done, out int attempts);
                double success = attempts > 0 ? 100.0 * done / attempts : 0;
                double respAvg = _pipeCount > 0 ? _pipeSum / _pipeCount : 0;
                double error = _trackTotal > 0 ? 100.0 * _trackBad / _trackTotal : 0;

                var sb = new StringBuilder();
                sb.AppendLine("신명놀이터 성능지표 측정 결과");
                sb.AppendLine($"측정 시간: {_startedAt:yyyy-MM-dd HH:mm:ss} ~ {DateTime.Now:HH:mm:ss}");
                sb.AppendLine();
                sb.AppendLine($"1. 인터랙션 성공률        목표 {TargetSuccessRatePct:0}% 이상   측정 {Pct(done, attempts)}   {Verdict(attempts > 0, success >= TargetSuccessRatePct)}");
                sb.AppendLine($"2. 인터랙션 반응속도      목표 {TargetResponseMs:0}ms 이하  측정 {(_pipeCount > 0 ? respAvg.ToString("0.0", Inv) + "ms" : "-")}   {Verdict(_pipeCount > 0, respAvg <= TargetResponseMs)}");
                sb.AppendLine($"3. 위치/동작 판정 오차율  목표 {TargetJudgeErrorPct:0}% 이하    측정 {Pct(_trackBad, _trackTotal)}   {Verdict(_trackTotal > 0, error <= TargetJudgeErrorPct)}");
                sb.AppendLine();
                sb.AppendLine("----------------------------------------");
                sb.AppendLine("계산 방법");
                sb.AppendLine();
                sb.AppendLine("1. 성공률 = 인식이 끝까지 된 횟수 ÷ 인식을 시작한 횟수");
                sb.AppendLine($"   {done}회 ÷ {attempts}회  (인식 도중 손이나 몸을 놓친 횟수 {attempts - done}회)");
                foreach (var kind in new[] { Dwell, Pull, Arrival })
                {
                    var s = Stat(kind);
                    sb.AppendLine($"   - {KindName(kind)}: {s.Done}회 ÷ {s.Done + s.Lost}회");
                }
                sb.AppendLine();
                sb.AppendLine("2. 반응속도 = 카메라 영상을 받은 뒤 화면의 손 위치가 바뀔 때까지 걸린 시간 (평균)");
                sb.AppendLine(_pipeCount > 0
                    ? $"   {_pipeCount}번 측정 · 평균 {respAvg:0.0}ms · 가장 느렸을 때 {_pipeMax:0.0}ms"
                    : "   측정값 없음");
                sb.AppendLine();
                sb.AppendLine("3. 판정 오차율 = 손 위치를 잘못 잡은 횟수 ÷ 손 위치를 잡은 전체 횟수");
                sb.AppendLine($"   {_trackBad}회 ÷ {_trackTotal}회");
                sb.AppendLine();
                sb.AppendLine("※ 카메라로 조작한 것만 계산한다. 사용자가 무엇을 골랐는지는 계산에 넣지 않는다.");
                sb.AppendLine($"※ 자세한 기록: {Path.GetFileName(_csvPath)}");

                File.WriteAllText(_summaryPath, sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PerfLog] 요약 저장 실패: {e.Message}");
            }
        }

        static string KindName(string kind) => kind == Dwell ? "머물러 선택" : kind == Pull ? "당기기" : "발판 이동";
    }

    /// PerfLog 의 주기 처리·종료 처리를 맡는 상주 오브젝트 (PerfLog.Boot 가 만든다)
    [AddComponentMenu("")]
    public sealed class PerfLogRunner : MonoBehaviour
    {
        void Update() => PerfLog.Tick(Time.unscaledDeltaTime);

        void OnApplicationQuit() => PerfLog.Close();
    }
}
