using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

[DefaultExecutionOrder(-5000)]
public class CSVBodyPoseProvider : MonoBehaviour
{
    [Header("CSV Source (BodyPoseLayer3)")]
    public TextAsset csvText;
    public string csvPath; // absolute or relative to Application.persistentDataPath

    [Header("Target Avatar")]
    public Animator animator; // must be humanoid
    [Tooltip("If true, drive hips position/rotation too. If false, keep hips from Animator.")]
    public bool applyHips = true;

    [Header("Which Space to Apply")]
    [Tooltip("Use hips-local pose (pxH/qH columns). Recommended.")]
    public bool useHipsLocal = true;

    [Header("What to Drive")]
    public bool drivePosition = true;
    public bool driveRotation = true;
    [Tooltip("If true, skip driving eye bones (LeftEye/RightEye). Useful when eye pose is driven separately.")]
    public bool excludeEyes = true;

    [Header("Playback")]
    public bool playOnStart = true;
    public bool loop = true;
    public float playbackSpeed = 1f;
    public bool preferOvrTimestamp = true;
    public double startTimeOffset = 0.0;

    [Header("Diagnostics")]
    public bool verbose = true;

    class BoneSample
    {
        public bool hasData;
        public Vector3 pW; public Quaternion qW;
        public Vector3 pH; public Quaternion qH;
    }

    class Frame
    {
        public double tSec;
        public double unityRealtime;
        public int frameIdx;
        public long seq;
        public int bodyValid;

        // keyed by HumanBodyBones enum
        public Dictionary<HumanBodyBones, BoneSample> bone = new Dictionary<HumanBodyBones, BoneSample>(64);
    }

    private readonly List<Frame> _frames = new List<Frame>(2048);
    private Transform[] _boneTr; // cache
    private Transform _hips;

    private bool _loaded;
    private bool _playing;
    private double _t0Realtime;
    private double _tStart, _tEnd;

    void Awake()
    {
        if (animator == null) animator = GetComponentInChildren<Animator>();
        if (animator == null || !animator.isHuman)
        {
            Debug.LogError("[CSVBodyPoseReplay] Missing humanoid Animator.");
            enabled = false;
            return;
        }

        CacheBones();

        if (!LoadCsv() || _frames.Count == 0)
        {
            Debug.LogError("[CSVBodyPoseReplay] Failed to load CSV or empty.");
            enabled = false;
            return;
        }

        _tStart = GetFrameTimestamp(0);
        _tEnd = GetFrameTimestamp(_frames.Count - 1);

        _playing = playOnStart;
        _t0Realtime = Time.realtimeSinceStartupAsDouble;
        _loaded = true;

        if (verbose)
            Debug.Log($"[CSVBodyPoseReplay] Loaded {_frames.Count} frames t=[{_tStart:F3}..{_tEnd:F3}] useHipsLocal={useHipsLocal}");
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

    void CacheBones()
    {
        int n = (int)HumanBodyBones.LastBone;
        _boneTr = new Transform[n];
        for (int i = 0; i < n; i++)
            _boneTr[i] = animator.GetBoneTransform((HumanBodyBones)i);

        _hips = animator.GetBoneTransform(HumanBodyBones.Hips);
    }

    double GetFrameTimestamp(int idx) => preferOvrTimestamp ? _frames[idx].tSec : _frames[idx].unityRealtime;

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

        // Build hips frame to reconstruct world from hips-local if requested
        Quaternion hipsRotW = _hips ? _hips.rotation : Quaternion.identity;
        Vector3 hipsPosW = _hips ? _hips.position : Vector3.zero;

        // If we are applying hips from the recording, we should update hips first.
        if (applyHips && _hips != null && f.bone.TryGetValue(HumanBodyBones.Hips, out var hipsSample) && hipsSample.hasData)
        {
            if (useHipsLocal)
            {
                // hips-local of hips is basically identity-relative; but your logger computed hips-local relative to hips,
                // so for Hips itself pH should be ~0 and qH ~identity. So use world columns for hips.
                if (drivePosition) _hips.position = hipsSample.pW;
                if (driveRotation) _hips.rotation = hipsSample.qW;
            }
            else
            {
                if (drivePosition) _hips.position = hipsSample.pW;
                if (driveRotation) _hips.rotation = hipsSample.qW;
            }

            hipsRotW = _hips.rotation;
            hipsPosW = _hips.position;
        }

        Quaternion invHipsRotW = Quaternion.Inverse(hipsRotW);

        // Apply every recorded bone
        foreach (var kv in f.bone)
        {
            var bone = kv.Key;
            var s = kv.Value;
            if (!s.hasData) continue;

            // skip hips if we're not applying them
            if (!applyHips && bone == HumanBodyBones.Hips) continue;

            // === new: optionally skip eye bones so eye CSV provider can drive them ===
            if (excludeEyes && (bone == HumanBodyBones.LeftEye || bone == HumanBodyBones.RightEye))
                continue;

            int bi = (int)bone;
            if (bi < 0 || bi >= _boneTr.Length) continue;

            var tr = _boneTr[bi];
            if (tr == null) continue;

            if (useHipsLocal)
            {
                // pW = hipsRotW * pH + hipsPosW
                // qW = hipsRotW * qH
                if (drivePosition)
                    tr.position = hipsRotW * s.pH + hipsPosW;
                if (driveRotation)
                    tr.rotation = hipsRotW * s.qH;
            }
            else
            {
                if (drivePosition) tr.position = s.pW;
                if (driveRotation) tr.rotation = s.qW;
            }
        }
    }

    bool LoadCsv()
    {
        string text = null;
        if (!string.IsNullOrEmpty(csvPath))
        {
            var p = Path.IsPathRooted(csvPath) ? csvPath : Path.Combine(Application.persistentDataPath, csvPath);
            if (!File.Exists(p))
            {
                Debug.LogError("[CSVBodyPoseProvider] CSV not found: " + p);
                return false;
            }
            text = File.ReadAllText(p);
        }
        else if (csvText != null) text = csvText.text;

        if (string.IsNullOrEmpty(text)) return false;

        _frames.Clear();
        var bySeq = new Dictionary<long, Frame>(2048);

        int ci_tSec = -1, ci_frame = -1, ci_seq = -1, ci_unityRt = -1;
        int ci_hasData = -1, ci_bodyValid = -1, ci_avatar = -1, ci_boneName = -1, ci_boneIndex = -1;
        int ci_pxW = -1, ci_pyW = -1, ci_pzW = -1, ci_qxW = -1, ci_qyW = -1, ci_qzW = -1, ci_qwW = -1;
        int ci_pxH = -1, ci_pyH = -1, ci_pzH = -1, ci_qxH = -1, ci_qyH = -1, ci_qzH = -1, ci_qwH = -1;

        using var sr = new StringReader(text);
        string line;
        bool headerSeen = false;

        while ((line = sr.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;

            var cols = line.Split(',');

            if (!headerSeen && cols.Length > 10 && cols[0].Trim() == "tSec")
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
                        case "hasData": ci_hasData = i; break;
                        case "bodyValid": ci_bodyValid = i; break;
                        case "avatarName": ci_avatar = i; break;
                        case "boneName": ci_boneName = i; break;
                        case "boneIndex": ci_boneIndex = i; break;

                        case "pxW": ci_pxW = i; break;
                        case "pyW": ci_pyW = i; break;
                        case "pzW": ci_pzW = i; break;
                        case "qxW": ci_qxW = i; break;
                        case "qyW": ci_qyW = i; break;
                        case "qzW": ci_qzW = i; break;
                        case "qwW": ci_qwW = i; break;

                        case "pxH": ci_pxH = i; break;
                        case "pyH": ci_pyH = i; break;
                        case "pzH": ci_pzH = i; break;
                        case "qxH": ci_qxH = i; break;
                        case "qyH": ci_qyH = i; break;
                        case "qzH": ci_qzH = i; break;
                        case "qwH": ci_qwH = i; break;
                    }
                }
                continue;
            }

            if (!headerSeen) continue;

            long seq = GetLong(cols, ci_seq, -1);
            if (seq < 0) continue;

            if (!bySeq.TryGetValue(seq, out var f))
            {
                f = new Frame
                {
                    tSec = GetDouble(cols, ci_tSec, 0.0),
                    unityRealtime = GetDouble(cols, ci_unityRt, 0.0),
                    frameIdx = GetInt(cols, ci_frame, 0),
                    seq = seq,
                    bodyValid = GetInt(cols, ci_bodyValid, 0),
                };
                bySeq[seq] = f;
            }
            else
            {
                // update timestamps if later rows overwrite
                f.tSec = GetDouble(cols, ci_tSec, f.tSec);
                f.unityRealtime = GetDouble(cols, ci_unityRt, f.unityRealtime);
            }

            int hasData = GetInt(cols, ci_hasData, 0);
            string boneName = GetString(cols, ci_boneName);

            if (!Enum.TryParse(boneName, out HumanBodyBones bone))
                continue;

            var s = new BoneSample();
            s.hasData = hasData != 0;

            if (s.hasData)
            {
                s.pW = new Vector3(GetFloat(cols, ci_pxW, 0), GetFloat(cols, ci_pyW, 0), GetFloat(cols, ci_pzW, 0));
                s.qW = new Quaternion(GetFloat(cols, ci_qxW, 0), GetFloat(cols, ci_qyW, 0), GetFloat(cols, ci_qzW, 0), GetFloat(cols, ci_qwW, 1));

                s.pH = new Vector3(GetFloat(cols, ci_pxH, 0), GetFloat(cols, ci_pyH, 0), GetFloat(cols, ci_pzH, 0));
                s.qH = new Quaternion(GetFloat(cols, ci_qxH, 0), GetFloat(cols, ci_qyH, 0), GetFloat(cols, ci_qzH, 0), GetFloat(cols, ci_qwH, 1));
            }

            f.bone[bone] = s;
            bySeq[seq] = f;
        }

        var list = new List<Frame>(bySeq.Values);
        list.Sort((a, b) => (preferOvrTimestamp ? a.tSec.CompareTo(b.tSec) : a.unityRealtime.CompareTo(b.unityRealtime)));
        _frames.AddRange(list);

        return _frames.Count > 0;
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