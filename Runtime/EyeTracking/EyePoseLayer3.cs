using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

public class EyePoseLayer3 : MonoBehaviour
{
    public enum Mode { TrackingSpace, HeadSpace, WorldSpace }

    [Header("Mode (we recommend HeadSpace for both Layer2/Layer3 logs)")]
    public Mode mode = Mode.HeadSpace;

    [Header("Reference transforms (only needed for HeadSpace)")]
    public Transform headWorld;          // e.g., CenterEyeAnchor (world pose)
    public Transform trackingSpaceRoot;  // e.g., OVRCameraRig root (world pose)

    [Header("Sampling")]
    public int warmupFrames = 30;
    public int sampleEveryNFrames = 1;
    public OVRPlugin.Step step = OVRPlugin.Step.Render;
    public bool preferOvrClock = true; // if true, use OVRPlugin.GetTimeInSeconds() for timestamps (which is the same clock used by OVREyeGaze), otherwise use Unity's Time.realtimeSinceStartupAsDouble

    [Header("Confidence gating (match OVREyeGaze behavior)")]
    [Range(0f, 1f)] public float confidenceThreshold = 0.5f;

    [Header("Output")]
    public string sessionTag = "session0";
    public int flushEveryNLines = 400;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    int _frames;
    long _seq;

    // Auto-detected OVREyeGaze components (one per eye) — Layer3 will use these when present.
    readonly Dictionary<int, OVREyeGaze> _ovrEyeGazes = new Dictionary<int, OVREyeGaze>();

    // warn once if there are no OVREyeGaze components in scene
    bool _noOVREyeGazeWarningLogged;

    private StringBuilder _sb;

    void OnEnable()
    {
        CacheOVREyeGazeComponents();
        InitWriter();

        _sb = new StringBuilder(1 << 14);

        _running = true;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "EyeLayer3_Writer" };
        _writerThread.Start();
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    void CacheOVREyeGazeComponents()
    {
        _ovrEyeGazes.Clear();
        try
        {
            var comps = FindObjectsOfType<OVREyeGaze>();
            foreach (var c in comps)
            {
                try
                {
                    int key = (int)c.Eye;
                    if (!_ovrEyeGazes.ContainsKey(key))
                        _ovrEyeGazes[key] = c;
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore if type not present */ }
    }

    void LateUpdate()
    {
        if (!_running || _writer == null) return;

        _frames++;
        if (_frames <= warmupFrames) return;
        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        SampleOnce();
    }

    void SampleOnce()
    {
        double tSec = MasterClockSeconds();
        int frame = Time.frameCount;
        double unityRt = Time.realtimeSinceStartupAsDouble;
        long seq = Interlocked.Increment(ref _seq);

        if (_ovrEyeGazes.Count == 0)
        {
            if (!_noOVREyeGazeWarningLogged)
            {
                Debug.LogWarning("[EyeLayer3] No OVREyeGaze components found in scene — Layer3 will not log without OVREyeGaze.");
                _noOVREyeGazeWarningLogged = true;
            }
            return;
        }

        // left — only log if a component exists
        if (_ovrEyeGazes.TryGetValue((int)OVREyeGaze.EyeId.Left, out var leftComp))
            WriteEyeFromOVREyeGaze(tSec, frame, seq, unityRt, "L", leftComp);

        // right — only log if a component exists
        if (_ovrEyeGazes.TryGetValue((int)OVREyeGaze.EyeId.Right, out var rightComp))
            WriteEyeFromOVREyeGaze(tSec, frame, seq, unityRt, "R", rightComp);
    }

    void WriteEyeFromOVREyeGaze(double tSec, int frame, long seq, double unityRt, string eye, OVREyeGaze comp)
    {
        int hasData = comp != null && comp.EyeTrackingEnabled ? 1 : 0;
        float conf = 0f;
        try { conf = comp.Confidence; } catch { conf = 0f; }
        int isValid = (hasData == 1 && conf >= confidenceThreshold) ? 1 : 0;

        // Use the component's transform (it represents the OVREyeGaze processed pose).
        Vector3 posW = comp != null ? comp.transform.position : Vector3.zero;
        Quaternion rotW = comp != null ? comp.transform.rotation : Quaternion.identity;

        // Convert to head-local for logging (head-space)
        Vector3 pH = Vector3.zero;
        Quaternion qH = Quaternion.identity;
        if (headWorld != null)
        {
            var invHead = Quaternion.Inverse(headWorld.rotation);
            pH = invHead * (posW - headWorld.position);
            qH = invHead * rotW;
        }
        else
        {
            // If no headWorld provided, assume transform is already in head-local / tracking space
            pH = posW;
            qH = rotW;
        }

        _sb.Clear();
        _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(frame).Append(',');
        _sb.Append(seq).Append(',');
        _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(eye).Append(',');
        _sb.Append(hasData).Append(',');
        _sb.Append(isValid).Append(',');
        _sb.Append(conf.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
        // head-local pos
        _sb.Append(pH.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pH.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(pH.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        // head-local rot
        _sb.Append(qH.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(qH.w.ToString("F7", CultureInfo.InvariantCulture));

        _queue.Enqueue(_sb.ToString());
    }

    void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"eye_layer3_{safeTag}.csv");

        _writer = new StreamWriter(new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,eye,hasData,isValid,confidence,pxH,pyH,pzH,qxH,qyH,qzH,qwH");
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
            Debug.LogError("[EyeLayer3] writer error: " + ex.Message);
        }
    }

    void Shutdown()
    {
        if (!_running) return;
        _running = false;
        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;
        _sb = null;
    }

    double MasterClockSeconds()
    {
        if (preferOvrClock) { try { return OVRPlugin.GetTimeInSeconds(); } catch { } }
        return Time.realtimeSinceStartupAsDouble;
    }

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