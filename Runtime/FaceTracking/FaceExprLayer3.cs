using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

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
    public string sessionTag = "session0";
    [Min(1)] public int flushEveryNLines = 400;

    string _filePath;
    StreamWriter _writer;
    Thread _writerThread;
    volatile bool _running;
    readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    int _sinceStart;
    long _seq;

    private StringBuilder _sb;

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

        _sb = new StringBuilder(1 << 14);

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
                int dot = rawName.LastIndexOf(".", StringComparison.Ordinal);
                string bsName = dot >= 0 ? rawName.Substring(dot + 1) : rawName;

                float w = smr.GetBlendShapeWeight(b); // 0..100 typically

                _sb.Clear();
                _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(frame).Append(',');
                _sb.Append(seq).Append(',');
                _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(m).Append(',');
                _sb.Append(EscapeCsv(smr.name)).Append(',');
                _sb.Append(bsCount).Append(',');
                _sb.Append(b).Append(',');
                _sb.Append(EscapeCsv(bsName)).Append(',');
                _sb.Append(w.ToString("F6", CultureInfo.InvariantCulture));

                Enqueue(_sb.ToString());
            }
        }
    }

    void WriteNoData(double tSec, int frame, long seq, double unityRt, string reason, int meshIndex, string meshName)
    {
        _sb.Clear();
        _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(frame).Append(',');
        _sb.Append(seq).Append(',');
        _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        _sb.Append(EscapeCsv(reason)).Append(',');
        _sb.Append(meshIndex).Append(',');
        _sb.Append(EscapeCsv(meshName)).Append(',');
        _sb.Append("NA,NA,NA");

        Enqueue(_sb.ToString());
    }

    void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"face_layer3_{safeTag}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        // Single header row only (no comment lines)
        _writer.WriteLine("tSec,frame,seq,unityRealtimeSec,meshIndex,meshName,blendShapeCount,blendShapeIndex,blendShapeName,weight");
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
        _sb = null;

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
