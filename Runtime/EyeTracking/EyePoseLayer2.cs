using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

public class EyeGazeLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    public int sampleEveryNFrames = 1;
    public int warmupFrames = 30;

    [Header("Runtime query")]
    public OVRPlugin.Step step = OVRPlugin.Step.Render;

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "session0";
    public int flushEveryNLines = 400;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
    private StringBuilder _sb;

    int _sinceStart = 0;
    long _seq = 0;

    OVRPlugin.EyeGazesState _eyeGazesState;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;

        InitWriter();

        _sb = new StringBuilder(1 << 14);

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

        _sb.Clear();
        _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(frame).Append(',');
        _sb.Append(seq).Append(',');
        _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(eye).Append(',');
        _sb.Append(hasData).Append(',');
        _sb.Append(isValid).Append(',');
        _sb.Append(conf.ToString("F2", CultureInfo.InvariantCulture)).Append(',');

        // gaze tracking pose + dir
        _sb.Append(pT.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pT.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pT.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qT.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qT.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qT.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qT.w.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dT.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dT.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dT.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');

        // gaze head-local pose + dir
        _sb.Append(pH.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pH.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pH.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.w.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dH.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dH.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(dH.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');

        // head tracking pose
        _sb.Append(headP.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headP.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headP.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headQ.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headQ.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headQ.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headQ.w.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(headPosValid).Append(',');
        _sb.Append(headOriValid).Append(',');
        _sb.Append(headPresent);

        _queue.Enqueue(_sb.ToString());
    }

    void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"eye_layer2_{safeTag}.csv");

        _writer = new StreamWriter(new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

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
        _sb = null;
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