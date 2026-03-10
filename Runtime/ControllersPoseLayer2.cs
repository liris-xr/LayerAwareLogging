using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

public class ControllersPoseLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    [Tooltip("Log every N onBeforeRender callbacks.")]
    public int sampleEveryNFrames = 1;

    [Tooltip("Number of initial render callbacks to skip before logging (warmup).")]
    public int warmupSamples = 30;

    [Header("Runtime query")]
    public OVRPlugin.Step step = OVRPlugin.Step.Render;

    [Header("Output")]
    public string sessionTag = "session0";
    public int flushEveryNLines = 200;

    private string _filePath;
    private StreamWriter _writer;
    private Thread _writerThread;
    private volatile bool _running;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    private int _sampleCounter = 0;
    private int _sinceStart = 0;
    private long _seq = 0;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupSamples < 0) warmupSamples = 0;

        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "ControllerCsvWriter"
        };
        _writerThread.Start();

        Application.onBeforeRender += OnBeforeRenderSample;

        Debug.Log($"[Controllers/L2] Logging to: {_filePath}");
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    private void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"controller_layer2_{safeTag}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false),
            1 << 16);

        // Single header row only (no comment lines)
        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,side,px,py,pz,qx,qy,qz,qw,linVx,linVy,linVz,angVx,angVy,angVz,posValid,oriValid,present");
        _writer.Flush();
    }

    private void OnBeforeRenderSample()
    {
        if (!_running || _writer == null) return;

        _sinceStart++;
        if (_sinceStart <= warmupSamples) return;

        _sampleCounter++;
        if (sampleEveryNFrames > 1 && (_sampleCounter % sampleEveryNFrames != 0))
            return;

        SampleNode("L", OVRPlugin.Node.ControllerLeft);
        SampleNode("R", OVRPlugin.Node.ControllerRight);
    }

    private void SampleNode(string side, OVRPlugin.Node node)
    {
        double tSec = SafeGetOvrTimeSeconds();
        int frame = Time.frameCount;
        long seq = Interlocked.Increment(ref _seq);
        double unityRt = Time.realtimeSinceStartupAsDouble;

        Vector3 p = Vector3.zero;
        Quaternion q = Quaternion.identity;
        Vector3 linVel = Vector3.zero;
        Vector3 angVel = Vector3.zero;

        int posValid = 0, oriValid = 0, present = 0;

        try
        {
            var pose = OVRPlugin.GetNodePose(node, step);
            p = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
            q = new Quaternion(pose.Orientation.x, pose.Orientation.y, pose.Orientation.z, pose.Orientation.w);
        }
        catch { }

        try
        {
            var lv = OVRPlugin.GetNodeVelocity(node, step);
            linVel = new Vector3(lv.x, lv.y, lv.z);
        }
        catch { }

        try
        {
            var av = OVRPlugin.GetNodeAngularVelocity(node, step);
            angVel = new Vector3(av.x, av.y, av.z);
        }
        catch { }

        try { posValid = OVRPlugin.GetNodePositionValid(node) ? 1 : 0; } catch { }
        try { oriValid = OVRPlugin.GetNodeOrientationValid(node) ? 1 : 0; } catch { }
        try { present = OVRPlugin.GetNodePresent(node) ? 1 : 0; } catch { }

        string line = string.Format(
            CultureInfo.InvariantCulture,
            "{0:F6},{1},{2},{3:F6},{4},{5:F6},{6:F6},{7:F6},{8:F7},{9:F7},{10:F7},{11:F7},{12:F6},{13:F6},{14:F6},{15:F6},{16:F6},{17:F6},{18},{19},{20}",
            tSec, frame, seq, unityRt, side,
            p.x, p.y, p.z,
            q.x, q.y, q.z, q.w,
            linVel.x, linVel.y, linVel.z,
            angVel.x, angVel.y, angVel.z,
            posValid, oriValid, present
        );

        _queue.Enqueue(line);
    }

    private void WriterLoop()
    {
        int sinceFlush = 0;
        try
        {
            while (_running)
            {
                if (_queue.TryDequeue(out string line))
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
            Debug.LogError("[Controllers/L2] writer error: " + ex.Message);
        }
    }

    private void Shutdown()
    {
        if (!_running) return;

        Application.onBeforeRender -= OnBeforeRenderSample;

        _running = false;
        try { _writerThread?.Join(500); } catch { }

        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        Debug.Log("[Controllers/L2] CSV logger closed: " + _filePath);
    }

    private static double SafeGetOvrTimeSeconds()
    {
        try { return OVRPlugin.GetTimeInSeconds(); }
        catch { return Time.realtimeSinceStartupAsDouble; }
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
