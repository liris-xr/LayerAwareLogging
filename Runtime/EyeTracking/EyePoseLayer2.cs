using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

[DefaultExecutionOrder(10000)]
public class EyeGazeLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    public int sampleEveryNFrames = 1;
    public int warmupFrames = 30;

    [Header("Runtime query")]
    public OVRPlugin.Step step = OVRPlugin.Step.Render; // predicted / render step

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "eye_L2";
    public int flushEveryNLines = 400;
    public int logcatEveryNSamples = 120;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    int _sinceStart = 0;
    int _emitted = 0;
    long _seq = 0;

    OVRPlugin.EyeGazesState _eyeGazesState;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;

        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "EyeGazeLayer2_Writer" };
        _writerThread.Start();

        Debug.Log($"[EyeL2] Logging to: {_filePath}");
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

    void SampleOnce()
    {
        double tSec = MasterClockSeconds();
        int frame = Time.frameCount;
        double unityRt = Time.realtimeSinceStartupAsDouble;
        long seq = Interlocked.Increment(ref _seq);

        // Head pose in tracking space (runtime)
        Vector3 headP = Vector3.zero;
        Quaternion headQ = Quaternion.identity;
        int headPosValid = 0, headOriValid = 0, headPresent = 0;

        try
        {
            var hp = OVRPlugin.GetNodePose(OVRPlugin.Node.Head, step);
            headP = new Vector3(hp.Position.x, hp.Position.y, hp.Position.z);
            headQ = new Quaternion(hp.Orientation.x, hp.Orientation.y, hp.Orientation.z, hp.Orientation.w);
        }
        catch { }

        try { headPosValid = OVRPlugin.GetNodePositionValid(OVRPlugin.Node.Head) ? 1 : 0; } catch { }
        try { headOriValid = OVRPlugin.GetNodeOrientationValid(OVRPlugin.Node.Head) ? 1 : 0; } catch { }
        try { headPresent = OVRPlugin.GetNodePresent(OVRPlugin.Node.Head) ? 1 : 0; } catch { }

        bool ok = false;
        try { ok = OVRPlugin.GetEyeGazesState(step, -1, ref _eyeGazesState); } catch { ok = false; }

        WriteEyeRow(tSec, frame, seq, unityRt, "L", ok ? (OVRPlugin.EyeGazeState?)_eyeGazesState.EyeGazes[0] : null,
            headP, headQ, headPosValid, headOriValid, headPresent);
        WriteEyeRow(tSec, frame, seq, unityRt, "R", ok ? (OVRPlugin.EyeGazeState?)_eyeGazesState.EyeGazes[1] : null,
            headP, headQ, headPosValid, headOriValid, headPresent);

        _emitted++;
        if (logcatEveryNSamples > 0 && (_emitted % logcatEveryNSamples == 0))
            Debug.Log($"[EyeL1] t={tSec:F3}s frame={frame} ok={(ok ? 1 : 0)} emitted={_emitted}");
    }

    void WriteEyeRow(
        double tSec, int frame, long seq, double unityRt, string eye,
        OVRPlugin.EyeGazeState? maybeState,
        Vector3 headP, Quaternion headQ, int headPosValid, int headOriValid, int headPresent)
    {
        int hasData = maybeState.HasValue ? 1 : 0;

        int isValid = 0;
        float conf = 0f;

        Vector3 pT = Vector3.zero;
        Quaternion qT = Quaternion.identity;
        Vector3 dT = Vector3.forward;

        // Head-local (still tracking space): inv(head) * gaze
        Vector3 pH = Vector3.zero;
        Quaternion qH = Quaternion.identity;
        Vector3 dH = Vector3.forward;

        if (maybeState.HasValue)
        {
            var st = maybeState.Value;
            isValid = st.IsValid ? 1 : 0;
            conf = st.Confidence;

            var ovrPose = st.Pose.ToOVRPose();
            pT = ovrPose.position;
            qT = ovrPose.orientation;
            dT = (qT * Vector3.forward).normalized;

            var invHead = Quaternion.Inverse(headQ);
            pH = invHead * (pT - headP);
            qH = invHead * qT;
            dH = (qH * Vector3.forward).normalized;
        }

        string line = string.Format(
            CultureInfo.InvariantCulture,
            "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7:F2}," +
            "{8:F6},{9:F6},{10:F6},{11:F7},{12:F7},{13:F7},{14:F7},{15:F6},{16:F6},{17:F6}," +
            "{18:F6},{19:F6},{20:F6},{21:F7},{22:F7},{23:F7},{24:F7},{25:F6},{26:F6},{27:F6}," +
            "{28:F6},{29:F6},{30:F6},{31:F7},{32:F7},{33:F7},{34:F7},{35},{36},{37}",
            tSec, frame, seq, unityRt,
            eye,
            hasData, isValid, conf,

            // gaze tracking pose + dir
            pT.x, pT.y, pT.z, qT.x, qT.y, qT.z, qT.w, dT.x, dT.y, dT.z,

            // gaze head-local pose + dir
            pH.x, pH.y, pH.z, qH.x, qH.y, qH.z, qH.w, dH.x, dH.y, dH.z,

            // head tracking pose
            headP.x, headP.y, headP.z, headQ.x, headQ.y, headQ.z, headQ.w,
            headPosValid, headOriValid, headPresent
        );

        _queue.Enqueue(line);
    }

    void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "eye_L2" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"eye_layer2_{safeTag}_{ts}.csv");

        _writer = new StreamWriter(new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("# EyePoseLayer2");
        _writer.WriteLine("# layer: 2");
        _writer.WriteLine("# source: OVRPlugin.GetEyeGazesState(step) + OVRPlugin.GetNodePose(Node.Head, step)");
        _writer.WriteLine("# note: captures runtime tracking-space eye samples BEFORE SDK gating/filtering (Layers 3)");
        _writer.WriteLine("# sample: Update() with DefaultExecutionOrder(10000)");
        _writer.WriteLine("# space: tracking/runtime space (NOT Unity world)");
        _writer.WriteLine("# time: tSec=OVRPlugin.GetTimeInSeconds() + unityRealtimeSec + Time.frameCount + seq");
        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,eye,hasData,isValid,confidence," +
                          "gpxT,gpyT,gpzT,gqxT,gqyT,gqzT,gqwT,gdxT,gdyT,gdzT," +
                          "gpxH,gpyH,gpzH,gqxH,gqyH,gqzH,gqwH,gdxH,gdyH,gdzH," +
                          "headPxT,headPyT,headPzT,headQxT,headQyT,headQzT,headQwT,headPosValid,headOriValid,headPresent");
        _writer.Flush();
    }

    void WriterLoop()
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
                    if (flushEveryNLines > 0 && sinceFlush >= flushEveryNLines)
                    {
                        _writer.Flush();
                        sinceFlush = 0;
                    }
                }
                else Thread.Sleep(2);
            }

            while (_queue.TryDequeue(out var tail)) _writer.WriteLine(tail);
            _writer.Flush();
        }
        catch (Exception ex)
        {
            Debug.LogError("[EyeL2] writer error: " + ex.Message);
        }
    }

    void Shutdown()
    {
        if (!_running) return;
        _running = false;
        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;
        Debug.Log("[EyeL2] CSV logger closed: " + _filePath);
    }

    double MasterClockSeconds()
    {
        if (preferOvrClock) { try { return OVRPlugin.GetTimeInSeconds(); } catch { } }
        return Time.realtimeSinceStartupAsDouble;
    }

    static string SanitizeFileName(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var invalid = Path.GetInvalidFileNameChars();
        var arr = s.ToCharArray();
        for (int i = 0; i < arr.Length; ++i)
            if (Array.IndexOf(invalid, arr[i]) >= 0) arr[i] = '_';
        return new string(arr);
    }
}