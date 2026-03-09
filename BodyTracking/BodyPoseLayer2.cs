
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

[DefaultExecutionOrder(10000)]
public class BodyPoseLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1;
    [Min(0)] public int warmupFrames = 30;

    [Header("Body Tracking Query (Layer 2)")]
    public OVRPlugin.BodyJointSet jointSet = OVRPlugin.BodyJointSet.UpperBody;
    public OVRPlugin.Step step = OVRPlugin.Step.Render; // only Render supported for body state

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "body_L2";
    [Min(1)] public int flushEveryNLines = 400;

    private string _filePath;
    private StreamWriter _writer;
    private Thread _writerThread;
    private volatile bool _running;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    private int _sinceStart;
    private long _seq;

    private OVRPlugin.BodyState _bodyState;

    // cached environment info (logged once in header)
    private string _nativeXrApi = "NA";
    private int _supported = -1;
    private int _enabled = -1;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;
        if (flushEveryNLines < 1) flushEveryNLines = 1;

        CacheEnvironmentInfo();
        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "BodyPoseLayer2_Writer"
        };
        _writerThread.Start();

        Debug.Log($"[Body/L2] Logging to: {_filePath}");
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    void Update()
    {
        if (!_running || _writer == null) return;

        _sinceStart++;
        if (_sinceStart <= warmupFrames) return;

        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        SampleOnce();
    }

    private void SampleOnce()
    {
        double tSec = MasterClockSeconds();
        double unityRt = Time.realtimeSinceStartupAsDouble;
        int frame = Time.frameCount;
        long seq = Interlocked.Increment(ref _seq);

        bool ok = false;
        string reason = "OK";

        try
        {
            ok = OVRPlugin.GetBodyState4(step, jointSet, ref _bodyState);
            if (!ok) reason = "CALL_FAILED";
            else if (_bodyState.JointLocations == null || _bodyState.JointLocations.Length == 0) reason = "NO_JOINTS";
        }
        catch
        {
            ok = false;
            reason = "EXCEPTION";
        }

        int hasData = ok ? 1 : 0;

        // Even if no data, emit one row so gaps are explicit.
        if (!ok || _bodyState.JointLocations == null || _bodyState.JointLocations.Length == 0)
        {
            Enqueue(string.Format(
                CultureInfo.InvariantCulture,
                "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7},{8},{9},NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA",
                tSec, frame, seq, unityRt,
                hasData, EscapeCsv(reason),
                EscapeCsv(jointSet.ToString()),
                // metadata fields (still write something stable)
                -1.0f,            // confidence
                -1,               // skeletonChangedCount
                -1.0,             // bodyStateTimeSec
                "NA",             // fidelity
                "NA",             // calibrationStatus
                                  // joint fields
                                  // jointIndex,jointName,posValid,oriValid,px,py,pz,qx,qy,qz,qw
                                  // will be NA
                                  // (kept as placeholders in the format string)
                ""
            ));
            return;
        }

        float confidence = _bodyState.Confidence;
        int skeletonChanged = (int)_bodyState.SkeletonChangedCount;

        // BodyState.Time is a double-ish timestamp coming from runtime; keep it as double.
        double bodyStateTime = _bodyState.Time;

        string fidelityStr = "NA";
        string calibStr = "NA";
        try { fidelityStr = _bodyState.Fidelity.ToString(); } catch { }
        try { calibStr = _bodyState.CalibrationStatus.ToString(); } catch { }

        var joints = _bodyState.JointLocations;
        int jointCount = joints.Length;

        for (int i = 0; i < jointCount; i++)
        {
            var jl = joints[i];
            var pose = jl.Pose;

            int posValid = jl.PositionValid ? 1 : 0;
            int oriValid = jl.OrientationValid ? 1 : 0;
            string jointName = TryJointName(i, jointSet);

            Enqueue(string.Format(
                CultureInfo.InvariantCulture,
                "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7},{8:F3},{9},{10:F6},{11},{12},{13},{14},{15},{16:F6},{17:F6},{18:F6},{19:F7},{20:F7},{21:F7},{22:F7}",
                tSec, frame, seq, unityRt,
                hasData, EscapeCsv(reason),
                EscapeCsv(jointSet.ToString()),
                confidence,
                skeletonChanged,
                bodyStateTime,
                EscapeCsv(fidelityStr),
                EscapeCsv(calibStr),
                jointCount,
                i,
                EscapeCsv(jointName),
                posValid, oriValid,
                pose.Position.x, pose.Position.y, pose.Position.z,
                pose.Orientation.x, pose.Orientation.y, pose.Orientation.z, pose.Orientation.w
            ));
        }
    }

    private void CacheEnvironmentInfo()
    {
        try { _nativeXrApi = OVRPlugin.nativeXrApi.ToString(); } catch { _nativeXrApi = "NA"; }

        try { _supported = OVRPlugin.bodyTrackingSupported ? 1 : 0; } catch { _supported = -1; }
        try { _enabled = OVRPlugin.bodyTrackingEnabled ? 1 : 0; } catch { _enabled = -1; }
    }

    private void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "body_L2" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"body_layer2_{safeTag}_{ts}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("# BodyPoseLayer2");
        _writer.WriteLine("# layer: 2");
        _writer.WriteLine("# source: OVRPlugin.GetBodyState4(step=Render, jointSet=UpperBody|FullBody)");
        _writer.WriteLine("# space: runtime tracking space (NOT Unity world space)");
        _writer.WriteLine("# time: tSec=OVRPlugin.GetTimeInSeconds() + unityRealtimeSec + Time.frameCount");
        _writer.WriteLine($"# env.nativeXrApi={_nativeXrApi}");
        _writer.WriteLine($"# env.bodyTrackingSupported={_supported}");
        _writer.WriteLine($"# env.bodyTrackingEnabled={_enabled}");
        _writer.WriteLine("# reason: OK | CALL_FAILED | NO_JOINTS | EXCEPTION");
        _writer.WriteLine(
            "tSec,frame,seq,unityRealtimeSec," +
            "hasData,reason," +
            "skeletonType," +
            "confidence,skeletonChangedCount,bodyStateTimeSec,fidelity,calibrationStatus," +
            "jointCount,jointIndex,jointName,posValid,oriValid,px,py,pz,qx,qy,qz,qw"
        );
        _writer.Flush();
    }

    private void WriterLoop()
    {
        int sinceFlush = 0;
        try
        {
            while (_running)
            {
                if (_queue.TryDequeue(out var line))
                {
                    _writer.WriteLine(line);
                    sinceFlush++;
                    if (sinceFlush >= flushEveryNLines)
                    {
                        _writer.Flush();
                        sinceFlush = 0;
                    }
                }
                else Thread.Sleep(2);
            }

            while (_queue.TryDequeue(out var tail))
                _writer.WriteLine(tail);

            _writer.Flush();
        }
        catch (Exception e)
        {
            Debug.LogError("[Body/L2] writer error: " + e.Message);
        }
    }

    private void Shutdown()
    {
        if (!_running) return;
        _running = false;

        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        Debug.Log("[Body/L2] CSV closed: " + _filePath);
    }

    private void Enqueue(string line) => _queue.Enqueue(line);

    private double MasterClockSeconds()
    {
        if (preferOvrClock)
        {
            try { return OVRPlugin.GetTimeInSeconds(); }
            catch { }
        }
        return Time.realtimeSinceStartupAsDouble;
    }

    private static string TryJointName(int i, OVRPlugin.BodyJointSet set)
    {
        try
        {
            int baseIdx = set == OVRPlugin.BodyJointSet.FullBody
                ? (int)OVRPlugin.BoneId.FullBody_Start
                : (int)OVRPlugin.BoneId.Body_Start;

            var bid = (OVRPlugin.BoneId)(baseIdx + i);
            if (Enum.IsDefined(typeof(OVRPlugin.BoneId), bid)) return bid.ToString();
        }
        catch { }
        return "J" + i;
    }

    private static string EscapeCsv(string s) => string.IsNullOrEmpty(s) ? "NA" : s.Replace(",", ";");

    private static string SanitizeFileName(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var invalid = Path.GetInvalidFileNameChars();
        var arr = s.ToCharArray();
        for (int i = 0; i < arr.Length; ++i)
            if (Array.IndexOf(invalid, arr[i]) >= 0) arr[i] = '_';
        return new string(arr);
    }
}
