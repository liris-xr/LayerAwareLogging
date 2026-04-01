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

public class BodyPoseLayer3 : MonoBehaviour
{
    [Header("Source (Layer 3)")]
    public Animator animator; // Animator with Humanoid avatar. If null, searched in children.

    public CharacterRetargeter characterRetargeter; // Optional: CharacterRetargeter driving this avatar. Used only for validity flag.

    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1;
    [Min(0)] public int warmupFrames = 30;

    public bool sampleAtEndOfFrame = true; // Sample at end of frame so we capture the final pose used for rendering.

    [Header("Timestamp")]
    public bool preferOvrClock = true; // if true, use OVRPlugin.GetTimeInSeconds() for timestamps (which is the same clock used by body state time), otherwise use Unity's Time.realtimeSinceStartupAsDouble

    [Header("Output")]
    public string sessionTag = "session0";
    [Min(1)] public int flushEveryNLines = 400;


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

    private StringBuilder _sb;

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

        // allocate builder once with a generous initial capacity
        _sb = new StringBuilder(1 << 14);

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

        // World + hips-local to support replay that’s robust to world origin drift.
        Quaternion hipsRot = _hips ? _hips.rotation : Quaternion.identity;
        Vector3 hipsPos = _hips ? _hips.position : Vector3.zero;
        Quaternion invHipsRot = Quaternion.Inverse(hipsRot);

        for (int i = 0; i < JointOrder.Length; i++)
        {
            var joint = JointOrder[i];
            var tr = _jointTransforms[i];

            if (!tr)
            {
                _sb.Clear();
                _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(frame).Append(',');
                _sb.Append(seq).Append(',');
                _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
                _sb.Append(0).Append(','); // hasData
                _sb.Append(bodyValid).Append(',');
                _sb.Append(EscapeCsv(avatarName)).Append(',');
                _sb.Append(EscapeCsv(joint.ToString())).Append(',');
                _sb.Append(i);
                // append 14 NA fields (pxW..qwW, pxH..qwH)
                for (int k = 0; k < 14; k++) _sb.Append(",NA");

                Enqueue(_sb.ToString());
                continue;
            }

            // WORLD
            Vector3 pW = tr.position;
            Quaternion qW = tr.rotation;

            // HIPS-LOCAL
            Vector3 pH = invHipsRot * (pW - hipsPos);
            Quaternion qH = invHipsRot * qW;

            _sb.Clear();
            _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(frame).Append(',');
            _sb.Append(seq).Append(',');
            _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(1).Append(','); // hasData
            _sb.Append(bodyValid).Append(',');
            _sb.Append(EscapeCsv(avatarName)).Append(',');
            _sb.Append(EscapeCsv(joint.ToString())).Append(',');
            _sb.Append(i).Append(',');

            // world position
            _sb.Append(pW.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pW.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pW.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            // world rotation
            _sb.Append(qW.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qW.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qW.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qW.w.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            // hips-local position
            _sb.Append(pH.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pH.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pH.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            // hips-local rotation
            _sb.Append(qH.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qH.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qH.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(qH.w.ToString("F7", CultureInfo.InvariantCulture));

            Enqueue(_sb.ToString());
        }
    }

    private void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"body_layer3_{safeTag}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine(
            "tSec,frame,seq,unityRealtimeSec," +
            "hasData,bodyValid,avatarName,jointName,jointIndex," +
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

        _sb = null;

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