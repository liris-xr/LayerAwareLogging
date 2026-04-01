using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEngine;

public class FaceExprLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1;
    [Min(0)] public int warmupFrames = 30;

    public bool sampleAtEndOfFrame = true;

    [Header("Runtime query")]
    public OVRPlugin.Step step = OVRPlugin.Step.Render;

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "session0";
    [Min(1)] public int flushEveryNLines = 400;

    // ---------------- internals ----------------
    private string _filePath;
    private StreamWriter _writer;
    private Thread _writerThread;
    private volatile bool _running;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    private int _sinceStart;
    private long _seq;

    private OVRPlugin.FaceState _faceState;

    private static int ExprCount =>
        (int)OVRPlugin.FaceExpression2.Max;

    private StringBuilder _sb;

    // pre-cached expression names to avoid per-frame allocations
    private string[] _exprNames;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;
        if (flushEveryNLines < 1) flushEveryNLines = 1;

        InitWriter();

        _sb = new StringBuilder(1 << 14);

        // cache expression names once
        _exprNames = new string[ExprCount];
        for (int i = 0; i < ExprCount; i++)
            _exprNames[i] = ((OVRPlugin.FaceExpression2)i).ToString();

        _running = true;
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "FaceExprLayer2_Writer"
        };
        _writerThread.Start();

        Debug.Log($"[Face/L1] Logging to: {_filePath}");

        if (sampleAtEndOfFrame)
            StartCoroutine(EndOfFrameLoop());
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    void Update()
    {
        if (sampleAtEndOfFrame) return;

        _sinceStart++;
        SampleOnce();
    }

    IEnumerator EndOfFrameLoop()
    {
        while (true)
        {
            yield return new WaitForEndOfFrame();
            _sinceStart++;
            SampleOnce();
        }
    }

    private void SampleOnce()
    {
        if (!_running || _writer == null) return;

        if (_sinceStart <= warmupFrames) return;
        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        double tSec = MasterClockSeconds();
        double unityRt = Time.realtimeSinceStartupAsDouble;
        int frame = Time.frameCount;

        bool ok = false;
        try
        {
            ok = OVRPlugin.GetFaceState2(step, -1, ref _faceState);
        }
        catch { ok = false; }

        int hasData = ok ? 1 : 0;

        int isValid = 0;
        int isEyeFollowingBlendshapesValid = 0;

        float confUpper = 0f;
        float confLower = 0f;

        if (ok)
        {
            try { isValid = _faceState.Status.IsValid ? 1 : 0; } catch { isValid = 0; }
            try { isEyeFollowingBlendshapesValid = _faceState.Status.IsEyeFollowingBlendshapesValid ? 1 : 0; } catch { }

            try
            {
                confLower = (_faceState.ExpressionWeightConfidences != null &&
                             _faceState.ExpressionWeightConfidences.Length > (int)OVRPlugin.FaceRegionConfidence.Lower)
                    ? _faceState.ExpressionWeightConfidences[(int)OVRPlugin.FaceRegionConfidence.Lower]
                    : 0f;

                confUpper = (_faceState.ExpressionWeightConfidences != null &&
                             _faceState.ExpressionWeightConfidences.Length > (int)OVRPlugin.FaceRegionConfidence.Upper)
                    ? _faceState.ExpressionWeightConfidences[(int)OVRPlugin.FaceRegionConfidence.Upper]
                    : 0f;
            }
            catch { confLower = 0f; confUpper = 0f; }
        }

        for (int i = 0; i < ExprCount; i++)
        {
            long seq = Interlocked.Increment(ref _seq);

            string exprName = _exprNames != null && i < _exprNames.Length ? _exprNames[i] : ((OVRPlugin.FaceExpression2)i).ToString();

            if (!ok || _faceState.ExpressionWeights == null || i >= _faceState.ExpressionWeights.Length)
            {
                _sb.Clear();
                _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(frame).Append(',');
                _sb.Append(seq).Append(',');
                _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(hasData).Append(',');
                _sb.Append(isValid).Append(',');
                _sb.Append(isEyeFollowingBlendshapesValid).Append(',');
                _sb.Append(confUpper.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(confLower.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(i).Append(',');
                _sb.Append(EscapeCsv(exprName)).Append(',');
                _sb.Append("NA");
                Enqueue(_sb.ToString());
                continue;
            }

            float w = _faceState.ExpressionWeights[i];

            _sb.Clear();
            _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(frame).Append(',');
            _sb.Append(seq).Append(',');
            _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(hasData).Append(',');
            _sb.Append(isValid).Append(',');
            _sb.Append(isEyeFollowingBlendshapesValid).Append(',');
            _sb.Append(confUpper.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(confLower.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(i).Append(',');
            _sb.Append(EscapeCsv(exprName)).Append(',');
            _sb.Append(w.ToString("F6", CultureInfo.InvariantCulture));
            Enqueue(_sb.ToString());
        }
    }

    private void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"face_layer2_{safeTag}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine(
            "tSec,frame,seq,unityRealtimeSec," +
            "hasData,isValid,eyeFollowingBlendshapesValid," +
            "confUpper,confLower," +
            "exprIndex,exprName,weight"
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
            Debug.LogError("[Face/L2] writer error: " + e.Message);
        }
    }

    private void Shutdown()
    {
        if (!_running) return;
        _running = false;

        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        _sb = null;

        Debug.Log("[Face/L2] CSV closed: " + _filePath);
    }

    private void Enqueue(string line) => _queue.Enqueue(line);

    private double MasterClockSeconds()
    {
        if (preferOvrClock)
        {
            try { return OVRPlugin.GetTimeInSeconds(); } catch { }
        }
        return Time.realtimeSinceStartupAsDouble;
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
