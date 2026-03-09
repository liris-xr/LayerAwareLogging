// EyePoseLayer3.cs
// Layer 3 — SDK (OVREyeGaze / processed gaze)
// Logs SDK-processed eye-gaze that has passed through the device runtime (Layer 1) and engine/plugin (Layer 2)
// and been converted/filtered by SDK components (e.g., OVREyeGaze). This is Layer 3 in the project taxonomy.
//
// Captures:
//  - Processed per-eye pose in the selected coordinate mode (TrackingSpace / HeadSpace / WorldSpace)
//  - Confidence gating outcome (matches OVREyeGaze behavior when threshold applied)
//  - Final look rotation (rotation-only output intended for driving eyeballs)
//  - Runtime and app timestamps for alignment (OVRPlugin clock preferred)
// Space:
//  - Mode-dependent: TrackingSpace (runtime tracking), HeadSpace (relative to head), WorldSpace (Unity world via supplied refs).
// Timebase:
//  - tSec = OVRPlugin.GetTimeInSeconds() (preferred) + unityRealtimeSec + Time.frameCount + seq
// Purpose:
//  - Use this logger to capture what the SDK exposes to applications after SDK filtering/conversion.
//  - Compare Layer 1 vs Layer 3 logs to detect gating, implicit holds (stale samples), or SDK-level smoothing.
// Note:
//  - This file name follows the project taxonomy (EyePoseLayer3). Class name and runtime logic are unchanged.

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

[DefaultExecutionOrder(10050)]
public class EyePoseLoggerB : MonoBehaviour
{
    public enum Mode { TrackingSpace, HeadSpace, WorldSpace }

    [Header("Mode (match what you'd conceptually call 'Layer 2')")]
    public Mode mode = Mode.HeadSpace;

    [Header("Reference transforms (only needed for Head/World modes)")]
    public Transform headWorld;          // e.g., CenterEyeAnchor (world pose)
    public Transform trackingSpaceRoot;  // e.g., OVRCameraRig root (world pose)
    public Camera worldCamera;           // optional, for world reference

    [Header("Sampling")]
    public int warmupFrames = 30;
    public int sampleEveryNFrames = 1;
    public OVRPlugin.Step step = OVRPlugin.Step.Render;
    public bool preferOvrClock = true;

    [Header("Confidence gating (match OVREyeGaze behavior)")]
    [Range(0f, 1f)] public float confidenceThreshold = 0.5f;

    [Header("Output")]
    public string sessionTag = "eye_L3";
    public int flushEveryNLines = 400;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    int _frames;
    long _seq;

    OVRPlugin.EyeGazesState _eyeGazesState;

    void OnEnable()
    {
        if (!worldCamera) worldCamera = Camera.main;
        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "EyeB_Writer" };
        _writerThread.Start();
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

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

        bool ok = false;
        try { ok = OVRPlugin.GetEyeGazesState(step, -1, ref _eyeGazesState); }
        catch { ok = false; }

        WriteEye(tSec, frame, seq, unityRt, "L", ok ? (OVRPlugin.EyeGazeState?)_eyeGazesState.EyeGazes[0] : null);
        WriteEye(tSec, frame, seq, unityRt, "R", ok ? (OVRPlugin.EyeGazeState?)_eyeGazesState.EyeGazes[1] : null);
    }

    void WriteEye(double tSec, int frame, long seq, double unityRt, string eye, OVRPlugin.EyeGazeState? maybe)
    {
        int hasData = maybe.HasValue ? 1 : 0;
        int isValid = 0;
        float conf = 0f;

        // raw (tracking space)
        Vector3 pT = Vector3.zero;
        Quaternion qT = Quaternion.identity;

        // processed (chosen mode) pose
        Vector3 pM = Vector3.zero;
        Quaternion qM = Quaternion.identity;

        // final "look rotation" (rotation-only result you’d drive eyes with)
        Quaternion lookQ = Quaternion.identity;

        int passedConf = 0;

        if (maybe.HasValue)
        {
            var st = maybe.Value;
            isValid = st.IsValid ? 1 : 0;
            conf = st.Confidence;

            var ovrPose = st.Pose.ToOVRPose();
            pT = ovrPose.position;
            qT = ovrPose.orientation;

            if (isValid == 1 && conf >= confidenceThreshold)
            {
                passedConf = 1;

                // Convert to selected mode
                switch (mode)
                {
                    case Mode.TrackingSpace:
                        pM = pT;
                        qM = qT;
                        break;

                    case Mode.HeadSpace:
                        if (headWorld != null && trackingSpaceRoot != null)
                        {
                            // tracking->world: root * tracking
                            var worldPos = trackingSpaceRoot.TransformPoint(pT);
                            var worldRot = trackingSpaceRoot.rotation * qT;

                            // world->head local
                            var invHead = Quaternion.Inverse(headWorld.rotation);
                            pM = invHead * (worldPos - headWorld.position);
                            qM = invHead * worldRot;
                        }
                        else
                        {
                            // fallback: just track
                            pM = pT; qM = qT;
                        }
                        break;

                    case Mode.WorldSpace:
                        if (trackingSpaceRoot != null)
                        {
                            pM = trackingSpaceRoot.TransformPoint(pT);
                            qM = trackingSpaceRoot.rotation * qT;
                        }
                        else
                        {
                            pM = pT; qM = qT;
                        }
                        break;
                }

                // Compute a stable "look rotation": forward from qM
                Vector3 dir = (qM * Vector3.forward).normalized;

                // Choose an up vector. For head-space, use head up; else world up.
                Vector3 up = (mode == Mode.HeadSpace && headWorld != null) ? Vector3.up : Vector3.up;

                lookQ = Quaternion.LookRotation(dir, up);
            }
        }

        string line = string.Format(
            CultureInfo.InvariantCulture,
            "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7:F3},{8}," +
            "{9:F6},{10:F6},{11:F6},{12:F7},{13:F7},{14:F7},{15:F7}," +
            "{16:F6},{17:F6},{18:F6},{19:F7},{20:F7},{21:F7},{22:F7}," +
            "{23:F7},{24:F7},{25:F7},{26:F7}",
            tSec, frame, seq, unityRt,
            eye, hasData, isValid, conf, passedConf,
            // raw tracking pose
            pT.x, pT.y, pT.z, qT.x, qT.y, qT.z, qT.w,
            // processed pose (selected mode)
            pM.x, pM.y, pM.z, qM.x, qM.y, qM.z, qM.w,
            // final look rotation
            lookQ.x, lookQ.y, lookQ.z, lookQ.w
        );

        _queue.Enqueue(line);
    }

    void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"eye_layer3_{sessionTag}_{ts}.csv");

        _writer = new StreamWriter(new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("# EyePoseLayer3 — SDK Layer 3 (OVREyeGaze processed gaze)");
        _writer.WriteLine("# layer: 3");
        _writer.WriteLine("# source: SDK-processed gaze (OVREyeGaze-like behavior) reading OVRPlugin.GetEyeGazesState()");
        _writer.WriteLine("# note: captures SDK gating/coordinate conversion; compare with Layer 1 logs to detect masking/stale samples");
        _writer.WriteLine($"# mode={mode} step={step} confThreshold={confidenceThreshold}");
        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,eye,hasData,isValid,confidence,passedConf," +
                          "pxT,pyT,pzT,qxT,qyT,qzT,qwT," +
                          "pxM,pyM,pzM,qxM,qyM,qzM,qwM," +
                          "lookQx,lookQy,lookQz,lookQw");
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
            Debug.LogError("[EyeB] writer error: " + ex.Message);
        }
    }

    void Shutdown()
    {
        if (!_running) return;
        _running = false;
        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;
    }

    double MasterClockSeconds()
    {
        if (preferOvrClock) { try { return OVRPlugin.GetTimeInSeconds(); } catch { } }
        return Time.realtimeSinceStartupAsDouble;
    }
}
