using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

public class BodyPoseLayer2 : MonoBehaviour
{
    [Header("Sampling")]
    [Min(1)] public int sampleEveryNFrames = 1; // sample once every N frames (e.g. 1=every frame, 2=every other frame, etc.)
    [Min(0)] public int warmupFrames = 30; // skip this many frames at start to allow for stabilization (e.g. of tracking confidence)

    [Header("Body Tracking Query (Layer 2)")]
    public OVRPlugin.BodyJointSet jointSet = OVRPlugin.BodyJointSet.FullBody; // UpperBody or FullBody
    public OVRPlugin.Step step = OVRPlugin.Step.Render;

    [Header("Timestamp")]
    public bool preferOvrClock = true; // if true, use OVRPlugin.GetTimeInSeconds() for timestamps (which is the same clock used by body state time), otherwise use Unity's Time.realtimeSinceStartupAsDouble

    [Header("Output")]
    public string sessionTag = "session0";
    [Min(1)] public int flushEveryNLines = 400; // flush the StreamWriter every N lines to balance performance with data safety

    private string _filePath;
    private StreamWriter _writer;
    private Thread _writerThread;
    private volatile bool _running;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

    private int _sinceStart;
    private long _seq;

    private OVRPlugin.BodyState _bodyState;

    private StringBuilder _sb;

    // cached joint name strings to avoid per-frame Enum.ToString / IsDefined calls
    private string[] _jointNames;

    void OnEnable()
    {
        if (sampleEveryNFrames < 1) sampleEveryNFrames = 1;
        if (warmupFrames < 0) warmupFrames = 0;
        if (flushEveryNLines < 1) flushEveryNLines = 1;

        InitWriter();
        _sb = new StringBuilder(1 << 14);

        // lazy init joint name cache with a reasonable initial size
        _jointNames = new string[64];

        _running = true;
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "BodyPoseLayer2_Writer"
        };
        _writerThread.Start();

        Debug.Log($"[Body/L2] Logging to: {_filePath}");
    }

    void OnDisable()
    {
        // existing shutdown...
        _sb = null;
        _jointNames = null;
    }
    void OnApplicationQuit() => Shutdown();

    void Update()
    {
        if (!_running || _writer == null) return;

        _sinceStart++;
        if (_sinceStart <= warmupFrames) return;

        if (sampleEveryNFrames > 1 && (Time.frameCount % sampleEveryNFrames != 0)) return;

        SampleOnce();
    }

    private void EnsureJointNamesCapacity(int required)
    {
        if (_jointNames == null) _jointNames = new string[Math.Max(64, required)];
        if (required <= _jointNames.Length) return;
        int newSize = Math.Max(_jointNames.Length * 2, required);
        Array.Resize(ref _jointNames, newSize);
    }

    private void PopulateJointNameIfNeeded(int i)
    {
        if (_jointNames == null) _jointNames = new string[Math.Max(64, i + 1)];
        if (i < _jointNames.Length && _jointNames[i] != null) return;

        // ensure capacity
        if (i >= _jointNames.Length) EnsureJointNamesCapacity(i + 1);

        // compute once using existing TryJointName (it uses Enum.IsDefined) — safe to call at startup/resize time
        _jointNames[i] = TryJointName(i, jointSet);
    }

    private void SampleOnce()
    {
        double tSec = MasterClockSeconds();
        double unityRt = Time.realtimeSinceStartupAsDouble;
        int frame = Time.frameCount;
        long seq = Interlocked.Increment(ref _seq);

        bool ok = false;
        try
        {
            ok = OVRPlugin.GetBodyState4(step, jointSet, ref _bodyState);
        }
        catch
        {
            ok = false;
        }

        int hasData = ok ? 1 : 0;

        // if no data, emit a single placeholder row so gaps are explicit.
        if (!ok || _bodyState.JointLocations == null || _bodyState.JointLocations.Length == 0)
        {
            // Build placeholder line with reusable StringBuilder (replaces string[] + Join)
            _sb.Clear();
            _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(frame).Append(',');
            _sb.Append(seq).Append(',');
            _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(hasData).Append(',');
            _sb.Append(EscapeCsv(jointSet.ToString())).Append(',');
            _sb.Append((-1.0f).ToString("F3", CultureInfo.InvariantCulture)).Append(','); // confidence
            _sb.Append((-1)).Append(','); // skeletonChangedCount
            _sb.Append((-1.0).ToString("F6", CultureInfo.InvariantCulture)).Append(','); // bodyStateTimeSec
            _sb.Append("NA").Append(','); // fidelity
            _sb.Append("0"); // jointCount
            // append joint placeholders (11 placeholders: jointIndex, jointName, posValid, oriValid, px,py,pz,qx,qy,qz,qw)
            // The original had 11 "NA" after jointCount -- replicate structure: ",NA,NA,NA,NA,NA,NA,NA,NA,NA,NA,NA"
            for (int i = 0; i < 11; i++) _sb.Append(",NA");

            Enqueue(_sb.ToString());
            return;
        }

        float confidence = _bodyState.Confidence;
        int skeletonChanged = (int)_bodyState.SkeletonChangedCount;
        double bodyStateTime = _bodyState.Time;

        string fidelityStr = "NA";
        try { fidelityStr = _bodyState.Fidelity.ToString(); } catch { }

        var joints = _bodyState.JointLocations;
        int jointCount = joints.Length;

        // ensure joint name cache can hold jointCount
        EnsureJointNamesCapacity(jointCount);
        for (int i = 0; i < jointCount; i++)
        {
            PopulateJointNameIfNeeded(i);
        }

        for (int i = 0; i < jointCount; i++)
        {
            var jl = joints[i];
            var pose = jl.Pose;

            int posValid = jl.PositionValid ? 1 : 0;
            int oriValid = jl.OrientationValid ? 1 : 0;
            // use cached joint name to avoid per-frame Enum.ToString/IsDefined
            string jointName = (i < _jointNames.Length && _jointNames[i] != null) ? _jointNames[i] : ("J" + i);

            _sb.Clear();
            _sb.Append(tSec.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(frame).Append(',');
            _sb.Append(seq).Append(',');
            _sb.Append(unityRt.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(hasData).Append(',');
            _sb.Append(EscapeCsv(jointSet.ToString())).Append(',');
            _sb.Append(confidence.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(skeletonChanged).Append(',');
            _sb.Append(bodyStateTime.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(EscapeCsv(fidelityStr)).Append(',');
            _sb.Append(jointCount).Append(',');
            _sb.Append(i).Append(',');
            _sb.Append(EscapeCsv(jointName)).Append(',');
            _sb.Append(posValid).Append(',');
            _sb.Append(oriValid).Append(',');
            _sb.Append(pose.Position.x.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Position.y.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Position.z.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Orientation.x.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Orientation.y.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Orientation.z.ToString("F7", CultureInfo.InvariantCulture)).Append(',');
            _sb.Append(pose.Orientation.w.ToString("F7", CultureInfo.InvariantCulture));

            Enqueue(_sb.ToString());
        }
    }

    private void InitWriter()
    {
        string safeTag = SanitizeFileName(string.IsNullOrEmpty(sessionTag) ? "session0" : sessionTag);
        string dir = Application.persistentDataPath;
        _filePath = Path.Combine(dir, $"body_layer2_{safeTag}.csv");

        _writer = new StreamWriter(
            new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 1 << 16);

        _writer.WriteLine(
            "tSec,frame,seq,unityRealtimeSec," +
            "hasData,skeletonType,confidence,skeletonChangedCount,bodyStateTimeSec,fidelity," +
            "jointCount,jointIndex,jointName,posValid,oriValid,px,py,pz,qx,qy,qz,qw"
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
            Debug.LogError("[Body/L2] writer error: " + e.Message);
        }
    }

    private void Shutdown()
    {
        if (!_running) return;
        _running = false;

        try { _writerThread?.Join(500); } catch { }
        try { _writer?.Flush(); _writer?.Dispose(); } catch { }
        _writer = null;

        Debug.Log("[Body/L2] CSV closed: " + _filePath);
    }

    private void Enqueue(string line) => _queue.Enqueue(line);

    private double MasterClockSeconds()
    {
        if (preferOvrClock)
        {
            try { return OVRPlugin.GetTimeInSeconds(); }
            catch { }
        }
        return Time.realtimeSinceStartupAsDouble;
    }

    private static string TryJointName(int i, OVRPlugin.BodyJointSet set)
    {
        try
        {
            int baseIdx = set == OVRPlugin.BodyJointSet.FullBody
                ? (int)OVRPlugin.BoneId.FullBody_Start
                : (int)OVRPlugin.BoneId.Body_Start;

            var bid = (OVRPlugin.BoneId)(baseIdx + i);
            if (Enum.IsDefined(typeof(OVRPlugin.BoneId), bid)) return bid.ToString();
        }
        catch { }
        return "J" + i;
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