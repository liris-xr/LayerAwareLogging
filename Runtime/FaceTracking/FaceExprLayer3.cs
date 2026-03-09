using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

[DefaultExecutionOrder(20000)] 
public class FaceExprLayer3 : MonoBehaviour
{
    public SkinnedMeshRenderer[] meshes;
    public Meta.XR.Movement.FaceTracking.Samples.FaceRetargeterComponent retargeter;

    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1;
    [Min(0)] public int warmupFrames = 30;

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "face_L3";
    [Min(1)] public int flushEveryNLines = 800;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    int _sinceStart;
    long _seq;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;
        if (flushEveryNLines < 1) flushEveryNLines = 1;

        if ((meshes == null || meshes.Length == 0) && retargeter == null)
        {
            meshes = GetComponentsInChildren<SkinnedMeshRenderer>(true);
            if (meshes == null || meshes.Length == 0)
            {
                Debug.LogError("[Face/L3] No SkinnedMeshRenderers found/assigned. Disabled.");
                enabled = false;
                return;
            }
        }

        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "FaceExprLayer3_Writer" };
        _writerThread.Start();

        Debug.Log($"[Face/L3] Logging to: {_filePath}");
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    void LateUpdate()
    {
        if (!_running || _writer == null || meshes == null) return;

        _sinceStart++;
        if (_sinceStart <= warmupFrames) return;

        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        SampleOnce();
    }

    void SampleOnce()
    {
        double tSec = MasterClockSeconds();
        double unityRt = Time.realtimeSinceStartupAsDouble;
        int frame = Time.frameCount;
        long seq = Interlocked.Increment(ref _seq);

        for (int m = 0; m < meshes.Length; m++)
        {
            var smr = meshes[m];
            if (!smr || !smr.sharedMesh)
            {
                WriteNoData(tSec, frame, seq, unityRt, "NULL_MESH", m, smr ? smr.name : "NA");
                continue;
            }

            var mesh = smr.sharedMesh;
            int bsCount = mesh.blendShapeCount;

            for (int b = 0; b < bsCount; b++)
            {
                string rawName = mesh.GetBlendShapeName(b) ?? ("BS" + b);
                // Meta sample code strips prefix after last '.', do the same so names match FaceDriver logs/debug.
                int dot = rawName.LastIndexOf(".", StringComparison.Ordinal);
                string bsName = dot >= 0 ? rawName.Substring(dot + 1) : rawName;

                float w = smr.GetBlendShapeWeight(b); // 0..100 typically

                Enqueue(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:F6},{1},{2},{3:F6},OK,{4},{5},{6},{7},{8:F6},{9}",
                    tSec, frame, seq, unityRt,
                    m,
                    EscapeCsv(smr.name),
                    bsCount,
                    b,
                    EscapeCsv(bsName),
                    w
                ));
            }
        }
    }

    void WriteNoData(double tSec, int frame, long seq, double unityRt, string reason, int meshIndex, string meshName)
    {
        Enqueue(string.Format(
            CultureInfo.InvariantCulture,
            "{0:F6},{1},{2},{3:F6},{4},{5},{6},NA,NA,NA",
            tSec, frame, seq, unityRt,
            EscapeCsv(reason),
            meshIndex,
            EscapeCsv(meshName),
            -1
        ));
    }

    void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "face_L4D" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"face_layer3_{safeTag}_{ts}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("# FaceExprLayer3 — Meta Face Tracking Layer 3 (final applied blendshape weights)");
        _writer.WriteLine("# source: SkinnedMeshRenderer.GetBlendShapeWeight()");
        _writer.WriteLine("# sample: LateUpdate() (attempts to run after FaceDriver.Update)");
        _writer.WriteLine("# weights: typically 0..100 (Unity blendshape weight units)");
        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,reason,meshIndex,meshName,blendShapeCount,blendShapeIndex,blendShapeName,weight");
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
                    if (sinceFlush >= flushEveryNLines)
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
        catch (Exception e)
        {
            Debug.LogError("[Face/L3] writer error: " + e.Message);
        }
    }

    void Shutdown()
    {
        if (!_running) return;
        _running = false;

        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        Debug.Log("[Face/L3] CSV closed: " + _filePath);
    }

    void Enqueue(string line) => _queue.Enqueue(line);

    double MasterClockSeconds()
    {
        if (preferOvrClock)
        {
            try { return OVRPlugin.GetTimeInSeconds(); } catch { }
        }
        return Time.realtimeSinceStartupAsDouble;
    }

    static string EscapeCsv(string s) => string.IsNullOrEmpty(s) ? "NA" : s.Replace(",", ";");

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
