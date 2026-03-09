using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

[DefaultExecutionOrder(-6000)]
public class CSVFaceProvider : MonoBehaviour
{
    [Header("CSV Source (Face Layer 3)")]
    public TextAsset csvText;
    public string csvPath; // absolute or relative to Application.persistentDataPath

    [Header("Meshes to drive")]
    public SkinnedMeshRenderer[] meshes;

    [Header("Playback")]
    public bool playOnStart = true;
    public bool loop = true;
    public float playbackSpeed = 1f;
    public bool preferOvrTimestamp = true;
    public double startTimeOffset = 0.0;

    [Header("Diagnostics")]
    public bool verbose = true;

    class Frame
    {
        public double tSec;
        public double unityRt;
        public int frame;
        public long seq;
        // weights[meshIndex][blendShapeIndex] in same indices as in CSV
        public float[][] weights;
    }

    readonly List<Frame> _frames = new List<Frame>(4096);
    bool _loaded;
    bool _playing;
    double _t0Realtime;
    double _tStart, _tEnd;

    // cache: meshIndex -> blendShapeCount
    int[] _bsCounts;

    void Awake()
    {
        if (meshes == null || meshes.Length == 0)
            meshes = GetComponentsInChildren<SkinnedMeshRenderer>(true);

        if (meshes == null || meshes.Length == 0)
        {
            Debug.LogError("[CSVFaceProviderD] No meshes assigned/found.");
            enabled = false;
            return;
        }

        if (!LoadCsv())
        {
            Debug.LogError("[CSVFaceProviderD] Failed to load CSV.");
            enabled = false;
            return;
        }

        if (_frames.Count == 0)
        {
            Debug.LogError("[CSVFaceProviderD] No frames parsed.");
            enabled = false;
            return;
        }

        _tStart = GetTime(0);
        _tEnd = GetTime(_frames.Count - 1);

        _playing = playOnStart;
        _t0Realtime = Time.realtimeSinceStartupAsDouble;

        ApplyFrame(0);

        if (verbose)
            Debug.Log($"[CSVFaceProvider] Loaded frames={_frames.Count} meshes={meshes.Length} t=[{_tStart:F3}..{_tEnd:F3}]");
    }

    void Update()
    {
        if (!_playing || !_loaded || _frames.Count == 0) return;

        double clipLen = Math.Max(1e-9, _tEnd - _tStart);
        double elapsed = (Time.realtimeSinceStartupAsDouble - _t0Realtime) * playbackSpeed + startTimeOffset;

        if (loop) elapsed = ((elapsed % clipLen) + clipLen) % clipLen;
        else elapsed = Math.Min(Math.Max(0.0, elapsed), clipLen);

        double tTarget = _tStart + elapsed;
        int idx = FindFrameByTime(tTarget);
        ApplyFrame(idx);
    }

    public void Play() { _playing = true; _t0Realtime = Time.realtimeSinceStartupAsDouble; }
    public void Pause() => _playing = false;
    public void Stop() { _playing = false; ApplyFrame(0); }

    double GetTime(int idx) => preferOvrTimestamp ? _frames[idx].tSec : _frames[idx].unityRt;

    int FindFrameByTime(double t)
    {
        int n = _frames.Count;
        if (t <= GetTime(0)) return 0;
        if (t >= GetTime(n - 1)) return n - 1;

        int lo = 0, hi = n - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (GetTime(mid) <= t) lo = mid; else hi = mid;
        }
        return lo;
    }

    void ApplyFrame(int idx)
    {
        idx = Mathf.Clamp(idx, 0, _frames.Count - 1);
        var f = _frames[idx];
        if (f.weights == null) return;

        int meshN = Math.Min(meshes.Length, f.weights.Length);
        for (int m = 0; m < meshN; m++)
        {
            var smr = meshes[m];
            if (!smr || !smr.sharedMesh) continue;

            var ws = f.weights[m];
            if (ws == null) continue;

            int bsCount = smr.sharedMesh.blendShapeCount;
            int n = Math.Min(bsCount, ws.Length);
            for (int b = 0; b < n; b++)
            {
                smr.SetBlendShapeWeight(b, ws[b]);
            }
        }
    }

    bool LoadCsv()
    {
        string text = null;

        if (!string.IsNullOrEmpty(csvPath))
        {
            var p = csvPath;
            if (!Path.IsPathRooted(p)) p = Path.Combine(Application.persistentDataPath, p);
            if (!File.Exists(p))
            {
                Debug.LogError("[CSVFaceProvider] CSV not found: " + p);
                return false;
            }
            text = File.ReadAllText(p);
        }
        else if (csvText != null) text = csvText.text;

        if (string.IsNullOrEmpty(text)) return false;

        // Build expected blendshape counts per mesh for allocation
        _bsCounts = new int[meshes.Length];
        for (int i = 0; i < meshes.Length; i++)
            _bsCounts[i] = (meshes[i] && meshes[i].sharedMesh) ? meshes[i].sharedMesh.blendShapeCount : 0;

        // Parse indices from header
        bool headerSeen = false;
        int ci_tSec = -1, ci_frame = -1, ci_seq = -1, ci_unity = -1;
        int ci_reason = -1, ci_meshIdx = -1, ci_bsCount = -1, ci_bsIdx = -1, ci_w = -1;

        var bySeq = new Dictionary<long, Frame>(4096);

        using var sr = new StringReader(text);
        string line;

        while ((line = sr.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#")) continue;

            var cols = line.Split(',');

            if (!headerSeen)
            {
                if (cols.Length > 6 && cols[0].Trim() == "tSec")
                {
                    headerSeen = true;
                    for (int i = 0; i < cols.Length; i++)
                    {
                        switch (cols[i].Trim())
                        {
                            case "tSec": ci_tSec = i; break;
                            case "frame": ci_frame = i; break;
                            case "seq": ci_seq = i; break;
                            case "unityRealtimeSec": ci_unity = i; break;
                            case "reason": ci_reason = i; break;
                            case "meshIndex": ci_meshIdx = i; break;
                            case "blendShapeCount": ci_bsCount = i; break;
                            case "blendShapeIndex": ci_bsIdx = i; break;
                            case "weight": ci_w = i; break;
                        }
                    }
                    continue;
                }
                Debug.LogError("[CSVFaceProvider] Missing header row.");
                return false;
            }

            // skip bad rows
            string reason = GetString(cols, ci_reason);
            if (reason != null && reason != "OK") continue;

            long seq = GetLong(cols, ci_seq, -1);
            if (seq < 0) continue;

            int meshIdx = GetInt(cols, ci_meshIdx, -1);
            int bsIdx = GetInt(cols, ci_bsIdx, -1);
            float w = GetFloat(cols, ci_w, 0f);

            if (meshIdx < 0 || meshIdx >= meshes.Length) continue;
            if (bsIdx < 0) continue;

            if (!bySeq.TryGetValue(seq, out var f))
            {
                f = new Frame
                {
                    tSec = GetDouble(cols, ci_tSec, 0),
                    unityRt = GetDouble(cols, ci_unity, 0),
                    frame = GetInt(cols, ci_frame, 0),
                    seq = seq,
                    weights = new float[meshes.Length][]
                };

                // allocate per mesh arrays
                for (int m = 0; m < meshes.Length; m++)
                {
                    int n = Math.Max(0, _bsCounts[m]);
                    f.weights[m] = n > 0 ? new float[n] : Array.Empty<float>();
                }

                bySeq[seq] = f;
            }

            // write weight if index in range
            var arr = f.weights[meshIdx];
            if (bsIdx >= 0 && bsIdx < arr.Length) arr[bsIdx] = w;

            // keep timing
            f.tSec = GetDouble(cols, ci_tSec, f.tSec);
            f.unityRt = GetDouble(cols, ci_unity, f.unityRt);
            f.frame = GetInt(cols, ci_frame, f.frame);

            bySeq[seq] = f;
        }

        var list = new List<Frame>(bySeq.Values);
        list.Sort((a, b) => (preferOvrTimestamp ? a.tSec : a.unityRt).CompareTo(preferOvrTimestamp ? b.tSec : b.unityRt));

        _frames.Clear();
        _frames.AddRange(list);

        _loaded = true;
        return true;
    }

    static int GetInt(string[] c, int idx, int fallback)
    {
        if (idx < 0 || idx >= c.Length) return fallback;
        if (int.TryParse(c[idx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
        if (double.TryParse(c[idx].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return (int)d;
        return fallback;
    }
    static long GetLong(string[] c, int idx, long fallback)
    {
        if (idx < 0 || idx >= c.Length) return fallback;
        if (long.TryParse(c[idx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
        if (double.TryParse(c[idx].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return (long)d;
        return fallback;
    }
    static float GetFloat(string[] c, int idx, float fallback)
    {
        if (idx < 0 || idx >= c.Length) return fallback;
        var s = c[idx].Trim();
        if (s == "NA" || s.Length == 0) return fallback;
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
    static double GetDouble(string[] c, int idx, double fallback)
    {
        if (idx < 0 || idx >= c.Length) return fallback;
        var s = c[idx].Trim();
        if (s == "NA" || s.Length == 0) return fallback;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
    static string GetString(string[] c, int idx)
    {
        if (idx < 0 || idx >= c.Length) return null;
        var s = c[idx].Trim();
        return (s.Length == 0 || s == "NA") ? null : s;
    }
}
