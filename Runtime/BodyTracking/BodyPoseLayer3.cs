using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Collections;
using UnityEngine;
using Meta.XR.Movement.Retargeting;

[DefaultExecutionOrder(10000)]
public class BodyPoseLayer3 : MonoBehaviour
{
    [Header("Source (Layer 3)")]
    [Tooltip("Animator with Humanoid avatar. If null, searched in children.")]
    public Animator animator;

    [Tooltip("Optional: CharacterRetargeter driving this avatar. Used only for validity flag.")]
    public CharacterRetargeter characterRetargeter;

    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1;
    [Min(0)] public int warmupFrames = 30;

    [Tooltip("Sample at end of frame so we capture the final pose used for rendering.")]
    public bool sampleAtEndOfFrame = true;

    [Header("Timestamp")]
    public bool preferOvrClock = true;

    [Header("Output")]
    public string sessionTag = "body_L3";
    [Min(1)] public int flushEveryNLines = 400;

    // ---------------- internals ----------------
    private static readonly HumanBodyBones[] JointOrder =
        Enumerable.Range(0, (int)HumanBodyBones.LastBone)
                  .Select(i => (HumanBodyBones)i)
                  .ToArray();

    private Transform[] _jointTransforms;
    private Transform _hips;

    private string _filePath;
    private StreamWriter _writer;
    private Thread _writerThread;
    private volatile bool _running;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    private int _sinceStart;
    private long _seq;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;
        if (flushEveryNLines < 1) flushEveryNLines = 1;

        ResolveSources();
        if (animator == null || !animator.isHuman)
        {
            Debug.LogError("[Body/L3] Missing Humanoid Animator. Disabled.");
            enabled = false;
            return;
        }

        CacheJoints();
        InitWriter();

        _running = true;
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "BodyPoseLayer3_Writer"
        };
        _writerThread.Start();

        Debug.Log($"[Body/L3] Logging to: {_filePath}");

        if (sampleAtEndOfFrame)
            StartCoroutine(EndOfFrameLoop());
    }

    void OnDisable() => Shutdown();
    void OnApplicationQuit() => Shutdown();

    void LateUpdate()
    {
        if (!sampleAtEndOfFrame)
        {
            _sinceStart++;
            SampleOnce();
        }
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

    private void ResolveSources()
    {
        if (animator == null) animator = GetComponentInChildren<Animator>();

        if (characterRetargeter == null)
        {
            characterRetargeter = GetComponent<CharacterRetargeter>();
            if (characterRetargeter == null) characterRetargeter = GetComponentInParent<CharacterRetargeter>();
        }
    }

    private void CacheJoints()
    {
        _jointTransforms = new Transform[JointOrder.Length];
        for (int i = 0; i < JointOrder.Length; i++)
            _jointTransforms[i] = animator.GetBoneTransform(JointOrder[i]);

        _hips = animator.GetBoneTransform(HumanBodyBones.Hips);
    }

    private void SampleOnce()
    {
        if (!_running || _writer == null || animator == null) return;

        if (_sinceStart <= warmupFrames) return;

        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        double tSec = MasterClockSeconds();
        double unityRt = Time.realtimeSinceStartupAsDouble;
        int frame = Time.frameCount;
        long seq = Interlocked.Increment(ref _seq);

        int bodyValid = (characterRetargeter != null && characterRetargeter.IsValid) ? 1 : 0;
        string avatarName = animator.avatar != null ? animator.avatar.name : "unknown";

        // World + hips-local to support replay that's robust to world origin drift.
        Quaternion hipsRot = _hips ? _hips.rotation : Quaternion.identity;
        Vector3 hipsPos = _hips ? _hips.position : Vector3.zero;
        Quaternion invHipsRot = Quaternion.Inverse(hipsRot);

        var jointCount = JointOrder.Length;
        
        for (int i = 0; i < JointOrder.Length; i++)
        {
            var joint = JointOrder[i];
            var tr = _jointTransforms[i];

            if (!tr)
            {
                Enqueue(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7},{8},{9},NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA",
                    tSec, frame, seq, unityRt,
                    0,                 // hasData
                    bodyValid,
                    EscapeCsv(avatarName),
                    jointCount,
                    EscapeCsv(joint.ToString()),
                    i
                ));
                continue;
            }

            // WORLD
            Vector3 pW = tr.position;
            Quaternion qW = tr.rotation;

            // HIPS-LOCAL
            Vector3 pH = invHipsRot * (pW - hipsPos);
            Quaternion qH = invHipsRot * qW;

            Enqueue(string.Format(
                CultureInfo.InvariantCulture,
                "{0:F6},{1},{2},{3:F6},{4},{5},{6},{7},{8},{9}," +
                "{10:F6},{11:F6},{12:F6},{13:F7},{14:F7},{15:F7},{16:F7}," +
                "{17:F6},{18:F6},{19:F6},{20:F7},{21:F7},{22:F7},{23:F7}",
                tSec, frame, seq, unityRt,
                1,                 // hasData
                bodyValid,
                EscapeCsv(avatarName),
                jointCount,
                EscapeCsv(joint.ToString()),
                i,
                // world
                pW.x, pW.y, pW.z,
                qW.x, qW.y, qW.z, qW.w,
                // hips-local
                pH.x, pH.y, pH.z,
                qH.x, qH.y, qH.z, qH.w
            ));
        }
    }

    private void InitWriter()
    {
        string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "body_L4" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"body_layer3_{safeTag}_{ts}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine("# BodyPoseLayer3 – Meta SDK Layer 4");
        _writer.WriteLine("# source: Humanoid Animator joint transforms (post-retarget, post-animation)");
        _writer.WriteLine("# sample: End-of-frame (WaitForEndOfFrame) by default");
        _writer.WriteLine("# time: tSec=OVRPlugin.GetTimeInSeconds() + unityRealtimeSec + Time.frameCount + seq");
        _writer.WriteLine("# coords: Unity world + hips-local (for replay / drift-robustness)");
        _writer.WriteLine("# bodyValid: CharacterRetargeter.IsValid when available (else 0)");
        _writer.WriteLine("# note: joints missing on the avatar are logged as NA rows (hasData=0)");
        _writer.WriteLine("# jointOrder=" + string.Join(",", JointOrder.Select((j, i) => $"{i}:{j}")));
        _writer.WriteLine(
            "tSec,frame,seq,unityRealtimeSec," +
            "hasData,bodyValid,avatarName,jointCount,jointName,jointIndex," +
            "pxW,pyW,pzW,qxW,qyW,qzW,qwW," +
            "pxH,pyH,pzH,qxH,qyH,qzH,qwH"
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
            Debug.LogError("[Body/L3] writer error: " + e.Message);
        }
    }

    private void Shutdown()
    {
        if (!_running) return;
        _running = false;

        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        Debug.Log("[Body/L3] CSV closed: " + _filePath);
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