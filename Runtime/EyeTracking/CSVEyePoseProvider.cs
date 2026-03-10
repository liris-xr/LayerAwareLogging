
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

/// <summary>
/// Replay eye rotations from CSV produced by EyePoseLayer3 (OVREyeGaze-based).
/// Only rotations are applied (head-space if headTransform is set). Positions are ignored.
/// </summary>
[DefaultExecutionOrder(1000)]
public class CSVEyePoseProvider : MonoBehaviour
{
    public TextAsset csvAsset;

    [Header("Targets")]
    public Transform leftEyeTransform;
    public Transform rightEyeTransform;
    public Transform headTransform; // when set, rotations are interpreted as head-local

    [Header("Playback")]
    public bool playOnStart = true;
    public bool loop = true;
    public float playbackSpeed = 1f;
    public double startTimeOffset = 0.0;

    [Header("Mapping")]
    [Range(0f, 1f)] public float leftEyeWeight = 1f;
    [Range(0f, 1f)] public float rightEyeWeight = 1f;
    public float smoothingSeconds = 0.05f;
    public bool autoCalibrateAxis = true;
    public Vector3 axisCorrectionEuler = Vector3.zero;

    struct FrameSample
    {
        public double t;
        public int frame;
        public Quaternion? leftRot;
        public Quaternion? rightRot;
    }

    private readonly List<FrameSample> timeline = new List<FrameSample>();
    private int readIndex;
    private double playTime;
    private bool playing;
    private Quaternion axisCorrectionLeft = Quaternion.identity;
    private Quaternion axisCorrectionRight = Quaternion.identity;
    private Quaternion manualAxisCorrection = Quaternion.identity;

    void Start()
    {
        manualAxisCorrection = Quaternion.Euler(axisCorrectionEuler);
        axisCorrectionLeft = manualAxisCorrection;
        axisCorrectionRight = manualAxisCorrection;

        if (!LoadCsv())
        {
            Debug.LogError("[CSVEyePoseProvider] Failed to load CSV.");
            enabled = false;
            return;
        }

        if (timeline.Count == 0)
        {
            Debug.LogWarning("[CSVEyePoseProvider] No samples.");
            return;
        }

        if (autoCalibrateAxis) AutoCalibrate();

        if (playOnStart) { playTime = startTimeOffset; playing = true; }
    }

    void Update()
    {
        if (!playing || timeline.Count == 0) return;

        playTime += Time.deltaTime * playbackSpeed;
        double firstT = timeline[0].t;
        double lastT = timeline[timeline.Count - 1].t;
        double duration = lastT - firstT;
        if (duration <= 0) return;

        double relative;
        if (loop)
        {
            relative = firstT + (playTime - firstT) % duration;
            if (relative < firstT) relative += duration;
        }
        else
        {
            if (playTime > lastT) { relative = lastT; playing = false; }
            else relative = playTime;
        }

        while (readIndex < timeline.Count - 2 && timeline[readIndex + 1].t <= relative) readIndex++;
        while (readIndex > 0 && timeline[readIndex].t > relative) readIndex--;

        var a = timeline[readIndex];
        var b = timeline[Math.Min(readIndex + 1, timeline.Count - 1)];
        float interp = 0f;
        double dt = b.t - a.t;
        if (dt > 1e-6) interp = (float)((relative - a.t) / dt);

        if (leftEyeTransform != null && leftEyeWeight > 0f)
        {
            if (TryInterpolate(a.leftRot, b.leftRot, interp, out Quaternion rot))
                ApplyRotationToEye(leftEyeTransform, rot, leftEyeWeight, true);
        }

        if (rightEyeTransform != null && rightEyeWeight > 0f)
        {
            if (TryInterpolate(a.rightRot, b.rightRot, interp, out Quaternion rot))
                ApplyRotationToEye(rightEyeTransform, rot, rightEyeWeight, false);
        }
    }

    bool LoadCsv()
    {
        string text = csvAsset ? csvAsset.text : null;
        if (string.IsNullOrEmpty(text)) return false;

        timeline.Clear();

        using var sr = new StringReader(text);
        string line;
        // find header (skip comments/empty)
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("#")) continue;
            break;
        }
        if (line == null) return false;

        var header = line.Split(',').Select(h => h.Trim()).ToArray();
        int idxT = ColIndex(header, "tSec");
        int idxFrame = ColIndex(header, "frame");
        int idxEye = ColIndex(header, "eye");
        int idxHasData = ColIndex(header, "hasData");
        int idxIsValid = ColIndex(header, "isValid");
        // Use head-space quaternion columns (EyePoseLayer3 logs qxH/qyH/qzH/qwH)
        int idxQxH = ColIndex(header, "qxH");
        int idxQyH = ColIndex(header, "qyH");
        int idxQzH = ColIndex(header, "qzH");
        int idxQwH = ColIndex(header, "qwH");

        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("#")) continue;

            var tok = line.Split(',').Select(t => t.Trim()).ToArray();
            double t = ParseDouble(tok, idxT);
            int frame = ParseInt(tok, idxFrame);
            string eyeTag = idxEye >= 0 && idxEye < tok.Length ? tok[idxEye] : "";

            int hasData = GetIntSafe(tok, idxHasData, 0);
            int isValid = GetIntSafe(tok, idxIsValid, 0);

            Quaternion? q = null;
            if (hasData == 1 && isValid == 1)
            {
                if (TryParseQuat(tok, idxQxH, idxQyH, idxQzH, idxQwH, out var parsedQ))
                    q = parsedQ;
            }

            if (timeline.Count > 0 && timeline[timeline.Count - 1].frame == frame)
            {
                var last = timeline[timeline.Count - 1];
                if (eyeTag.Equals("L", StringComparison.OrdinalIgnoreCase)) last.leftRot = q ?? last.leftRot;
                else if (eyeTag.Equals("R", StringComparison.OrdinalIgnoreCase)) last.rightRot = q ?? last.rightRot;
                timeline[timeline.Count - 1] = last;
            }
            else
            {
                var fs = new FrameSample { t = t, frame = frame, leftRot = null, rightRot = null };
                if (eyeTag.Equals("L", StringComparison.OrdinalIgnoreCase)) fs.leftRot = q;
                else if (eyeTag.Equals("R", StringComparison.OrdinalIgnoreCase)) fs.rightRot = q;
                timeline.Add(fs);
            }
        }

        timeline.Sort((a, b) => a.t.CompareTo(b.t));
        return timeline.Count > 0;
    }

    // helpers
    static int ColIndex(string[] header, string name)
    {
        for (int i = 0; i < header.Length; i++)
            if (string.Equals(header[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    static double ParseDouble(string[] tok, int idx)
    {
        if (idx < 0 || idx >= tok.Length) return 0.0;
        var s = tok[idx];
        if (s == "NA" || s.Length == 0) return 0.0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0.0;
    }
    static int ParseInt(string[] tok, int idx)
    {
        if (idx < 0 || idx >= tok.Length) return 0;
        var s = tok[idx];
        if (s == "NA" || s.Length == 0) return 0;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) return (int)dv;
        return 0;
    }
    static int GetIntSafe(string[] tok, int idx, int fallback)
    {
        if (idx < 0 || idx >= tok.Length) return fallback;
        if (int.TryParse(tok[idx], out var v)) return v;
        return fallback;
    }
    static bool TryParseQuat(string[] tok, int ix, int iy, int iz, int iw, out Quaternion q)
    {
        q = Quaternion.identity;
        if (ix < 0 || iw >= tok.Length) return false;
        if (tok[ix] == "NA" || tok[iy] == "NA" || tok[iz] == "NA" || tok[iw] == "NA") return false;
        if (float.TryParse(tok[ix], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
            float.TryParse(tok[iy], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
            float.TryParse(tok[iz], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) &&
            float.TryParse(tok[iw], NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
        {
            q = new Quaternion(x, y, z, w);
            return true;
        }
        return false;
    }
    static bool TryInterpolate(Quaternion? a, Quaternion? b, float t, out Quaternion result)
    {
        result = Quaternion.identity;
        if (a.HasValue && b.HasValue) { result = Quaternion.Slerp(a.Value, b.Value, t); return true; }
        if (a.HasValue) { result = a.Value; return true; }
        if (b.HasValue) { result = b.Value; return true; }
        return false;
    }

    // Apply rotation only. Positions are intentionally ignored to match EyePoseLayer3 behavior.
    void ApplyRotationToEye(Transform eye, Quaternion recordedRot, float weight, bool isLeft)
    {
        if (weight <= 0f) return;

        Quaternion axis = isLeft ? axisCorrectionLeft : axisCorrectionRight;
        Quaternion corrected = recordedRot * axis;

        Quaternion desiredLocal;
        if (headTransform != null)
        {
            // recorded rotation is head-local: world = head * recorded
            Quaternion worldRot = headTransform.rotation * corrected;
            desiredLocal = eye.parent != null ? Quaternion.Inverse(eye.parent.rotation) * worldRot : worldRot;
        }
        else
        {
            desiredLocal = eye.parent != null ? Quaternion.Inverse(eye.parent.rotation) * corrected : corrected;
        }

        if (smoothingSeconds <= 0f)
            eye.localRotation = Quaternion.Slerp(eye.localRotation, desiredLocal, weight);
        else
        {
            float dt = Time.deltaTime;
            float smoothT = 1f - Mathf.Exp(-dt / Mathf.Max(1e-6f, smoothingSeconds));
            eye.localRotation = Quaternion.Slerp(eye.localRotation, desiredLocal, smoothT * weight);
        }
    }

    void AutoCalibrate()
    {
        Quaternion? qL = null, qR = null;
        foreach (var s in timeline)
        {
            if (!qL.HasValue && s.leftRot.HasValue) qL = s.leftRot.Value;
            if (!qR.HasValue && s.rightRot.HasValue) qR = s.rightRot.Value;
            if (qL.HasValue && qR.HasValue) break;
        }

        if (qL.HasValue && leftEyeTransform != null)
            axisCorrectionLeft = ComputeAxis(qL.Value, leftEyeTransform) * manualAxisCorrection;
        else axisCorrectionLeft = manualAxisCorrection;

        if (qR.HasValue && rightEyeTransform != null)
            axisCorrectionRight = ComputeAxis(qR.Value, rightEyeTransform) * manualAxisCorrection;
        else axisCorrectionRight = axisCorrectionLeft;
    }

    Quaternion ComputeAxis(Quaternion q0, Transform eye)
    {
        Quaternion parentRot = eye.parent ? eye.parent.rotation : Quaternion.identity;
        Quaternion baselineLocal = eye.localRotation;
        if (headTransform != null)
        {
            Quaternion headRot = headTransform.rotation;
            return Quaternion.Inverse(q0) * (Quaternion.Inverse(headRot) * (parentRot * baselineLocal));
        }
        else
        {
            return Quaternion.Inverse(q0) * (parentRot * baselineLocal);
        }
    }

    // Controls
    public void Play() { if (timeline.Count == 0) return; playing = true; double firstT = timeline[0].t; double lastT = timeline[timeline.Count - 1].t; if (playTime < firstT || playTime > lastT) playTime = firstT; readIndex = 0; }
    public void Pause() => playing = false;
    public void Stop() { playing = false; playTime = timeline.Count > 0 ? timeline[0].t : 0.0; readIndex = 0; }
}