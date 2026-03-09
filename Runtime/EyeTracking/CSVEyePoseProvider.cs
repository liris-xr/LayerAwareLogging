using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

/// <summary>
/// CSV playback provider for eye-gaze CSVs produced by `EyePoseLayer3`.
/// - Reads CSV rows (one row per eye per sample) and groups by frame index.
/// - Provides playback control (play/pause/stop/loop/speed) and APIs to query current left/right eye samples.
/// - Timebase: prefers OVRPlugin time if available (configurable).
/// </summary>
[DefaultExecutionOrder(-5000)]
public class CSVEyePoseProvider : MonoBehaviour
{
    [Header("CSV Source (EyePoseLayer3)")]
    public TextAsset csvText;
    public string csvPath; // absolute or relative to Application.persistentDataPath

    [Header("Playback")]
    public bool playOnStart = true;
    public bool loop = true;
    public float playbackSpeed = 1f;
    public bool preferOvrTimestamp = true;
    public double startTimeOffset = 0.0;

    [Header("Diagnostics")]
    public bool verbose = true;

    public struct EyeSample
    {
        public bool hasData;
        public bool isValid;
        public float confidence;
        public bool passedConf;

        // raw (tracking space)
        public Vector3 pxT; public Vector3 pyT_ => Vector3.zero; // placeholder to show intent if needed
        public Vector3 pT;
        public Quaternion qT;

        // processed (mode)
        public Vector3 pM;
        public Quaternion qM;

        // look rotation
        public Quaternion lookQ;
    }

    class Frame
    {
        public double tSec;
        public double unityRt;
        public int frameIdx;
        public long seq;
        public EyeSample left;
        public EyeSample right;
    }

    private readonly List<Frame> _frames = new List<Frame>(2048);
    private bool _loaded;
    private bool _playing;
    private double _t0Realtime;
    private double _tStart, _tEnd;

    // runtime cache
    private EyeSample _currentLeft;
    private EyeSample _currentRight;

    void Awake()
    {
        if (!LoadCsv() || _frames.Count == 0)
        {
            Debug.LogError("[CSVEyePoseProvider] Failed to load CSV or empty.");
            enabled = false;
            return;
        }

        _tStart = GetFrameTimestamp(0);
        _tEnd = GetFrameTimestamp(_frames.Count - 1);

        _playing = playOnStart;
        _t0Realtime = Time.realtimeSinceStartupAsDouble;
        _loaded = true;

        if (verbose) Debug.Log($"[CSVEyePoseProvider] Loaded {_frames.Count} frames t=[{_tStart:F3}..{_tEnd:F3}]");
    }

    void Update()
    {
        if (!_loaded || !_playing) return;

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

    // Public query APIs
    public EyeSample GetLeftEye() => _currentLeft;
    public EyeSample GetRightEye() => _currentRight;
    public bool IsAnyEyeValid() => _currentLeft.isValid || _currentRight.isValid;

    double GetFrameTimestamp(int idx) => preferOvrTimestamp ? _frames[idx].tSec : _frames[idx].unityRt;

    int FindFrameByTime(double t)
    {
        int n = _frames.Count;
        if (t <= GetFrameTimestamp(0)) return 0;
        if (t >= GetFrameTimestamp(n - 1)) return n - 1;

        int lo = 0, hi = n - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (GetFrameTimestamp(mid) <= t) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    void ApplyFrame(int idx)
    {
        idx = Mathf.Clamp(idx, 0, _frames.Count - 1);
        var f = _frames[idx];

        _currentLeft = f.left;
        _currentRight = f.right;
    }

    bool LoadCsv()
    {
        string text = null;
        if (!string.IsNullOrEmpty(csvPath))
        {
            var p = Path.IsPathRooted(csvPath) ? csvPath : Path.Combine(Application.persistentDataPath, csvPath);
            if (!File.Exists(p)) return false;
            text = File.ReadAllText(p);
        }
        else if (csvText != null) text = csvText.text;

        if (string.IsNullOrEmpty(text)) return false;

        _frames.Clear();
        var byFrame = new Dictionary<int, Frame>();

        // header indices (based on EyePoseLayer3 writer)
        int ci_tSec = -1, ci_frame = -1, ci_seq = -1, ci_unityRt = -1;
        int ci_eye = -1, ci_hasData = -1, ci_isValid = -1, ci_conf = -1, ci_passed = -1;
        int ci_pxT = -1, ci_pyT = -1, ci_pzT = -1, ci_qxT = -1, ci_qyT = -1, ci_qzT = -1, ci_qwT = -1;
        int ci_pxM = -1, ci_pyM = -1, ci_pzM = -1, ci_qxM = -1, ci_qyM = -1, ci_qzM = -1, ci_qwM = -1;
        int ci_lookQx = -1, ci_lookQy = -1, ci_lookQz = -1, ci_lookQw = -1;

        using var sr = new StringReader(text);
        string line;
        bool headerSeen = false;

        while ((line = sr.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#"))
            {
                // possible metadata (not required)
                continue;
            }

            var cols = line.Split(',');
            if (!headerSeen && cols.Length > 8 && cols[0].Trim() == "tSec")
            {
                headerSeen = true;
                for (int i = 0; i < cols.Length; i++)
                {
                    switch (cols[i].Trim())
                    {
                        case "tSec": ci_tSec = i; break;
                        case "frame": ci_frame = i; break;
                        case "seq": ci_seq = i; break;
                        case "unityRealtimeSec": ci_unityRt = i; break;
                        case "eye": ci_eye = i; break;
                        case "hasData": ci_hasData = i; break;
                        case "isValid": ci_isValid = i; break;
                        case "confidence": ci_conf = i; break;
                        case "passedConf": ci_passed = i; break;

                        case "pxT": ci_pxT = i; break;
                        case "pyT": ci_pyT = i; break;
                        case "pzT": ci_pzT = i; break;
                        case "qxT": ci_qxT = i; break;
                        case "qyT": ci_qyT = i; break;
                        case "qzT": ci_qzT = i; break;
                        case "qwT": ci_qwT = i; break;

                        case "pxM": ci_pxM = i; break;
                        case "pyM": ci_pyM = i; break;
                        case "pzM": ci_pzM = i; break;
                        case "qxM": ci_qxM = i; break;
                        case "qyM": ci_qyM = i; break;
                        case "qzM": ci_qzM = i; break;
                        case "qwM": ci_qwM = i; break;

                        case "lookQx": ci_lookQx = i; break;
                        case "lookQy": ci_lookQy = i; break;
                        case "lookQz": ci_lookQz = i; break;
                        case "lookQw": ci_lookQw = i; break;
                    }
                }
                continue;
            }

            if (!headerSeen) continue;

            int frameIdx = GetInt(cols, ci_frame, -1);
            if (frameIdx < 0) continue;

            if (!byFrame.TryGetValue(frameIdx, out var f))
            {
                f = new Frame
                {
                    tSec = GetDouble(cols, ci_tSec, 0.0),
                    unityRt = GetDouble(cols, ci_unityRt, 0.0),
                    frameIdx = frameIdx,
                    seq = GetLong(cols, ci_seq, 0),
                    left = default,
                    right = default
                };
                byFrame[frameIdx] = f;
            }

            string eye = GetString(cols, ci_eye)?.ToUpperInvariant();
            bool hasData = GetInt(cols, ci_hasData, 0) != 0;

            EyeSample s = new EyeSample
            {
                hasData = hasData,
                isValid = GetInt(cols, ci_isValid, 0) != 0,
                confidence = GetFloat(cols, ci_conf, 0f),
                passedConf = GetInt(cols, ci_passed, 0) != 0,
                pT = new Vector3(GetFloat(cols, ci_pxT, 0f), GetFloat(cols, ci_pyT, 0f), GetFloat(cols, ci_pzT, 0f)),
                qT = new Quaternion(GetFloat(cols, ci_qxT, 0f), GetFloat(cols, ci_qyT, 0f), GetFloat(cols, ci_qzT, 0f), GetFloat(cols, ci_qwT, 1f)),
                pM = new Vector3(GetFloat(cols, ci_pxM, 0f), GetFloat(cols, ci_pyM, 0f), GetFloat(cols, ci_pzM, 0f)),
                qM = new Quaternion(GetFloat(cols, ci_qxM, 0f), GetFloat(cols, ci_qyM, 0f), GetFloat(cols, ci_qzM, 0f), GetFloat(cols, ci_qwM, 1f)),
                lookQ = new Quaternion(GetFloat(cols, ci_lookQx, 0f), GetFloat(cols, ci_lookQy, 0f), GetFloat(cols, ci_lookQz, 0f), GetFloat(cols, ci_lookQw, 1f))
            };

            if (eye == "L" || eye == "LEFT")
                f.left = s;
            else
                f.right = s;

            byFrame[frameIdx] = f;
        }

        var list = new List<Frame>(byFrame.Values);
        list.Sort((a, b) => (preferOvrTimestamp ? a.tSec.CompareTo(b.tSec) : a.unityRt.CompareTo(b.unityRt)));
        _frames.AddRange(list);

        return _frames.Count > 0;
    }

    // parsing helpers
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
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
        return fallback;
    }

    static double GetDouble(string[] c, int idx, double fallback)
    {
        if (idx < 0 || idx >= c.Length) return fallback;
        var s = c[idx].Trim();
        if (s == "NA" || s.Length == 0) return fallback;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
        return fallback;
    }

    static string GetString(string[] c, int idx)
    {
        if (idx < 0 || idx >= c.Length) return null;
        var s = c[idx].Trim();
        if (s.Length == 0 || s == "NA") return null;
        return s.Replace(";", ",");
    }
}