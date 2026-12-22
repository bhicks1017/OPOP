using System.Reflection;
using System.Runtime.InteropServices;
using OPOP.NDI;

var assembly = typeof(NDISender).Assembly;
var receiverType = assembly.GetType("OPOP.NDI.NDIInputReceiver", true)!;
var audioType = receiverType.GetNestedType("NDIlib_audio_frame_v3_t", BindingFlags.NonPublic)!;
var convert = receiverType.GetMethod("ConvertToInterleavedFloatSamples", BindingFlags.NonPublic | BindingFlags.Static)!;
int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS: {name}");
    passed++;
}
object Frame(IntPtr data, int channels, int samples, int stride, int fourCC = 0x70544C46)
{
    var frame = Activator.CreateInstance(audioType)!;
    foreach (var entry in new Dictionary<string, object> { ["p_data"] = data, ["no_channels"] = channels, ["no_samples"] = samples, ["channel_stride_in_bytes"] = stride, ["FourCC"] = fourCC })
        audioType.GetField(entry.Key)!.SetValue(frame, entry.Value);
    return frame;
}
float[] Convert(object frame) => (float[])convert.Invoke(null, new[] { frame })!;
Check(IntPtr.Size == 8 && Marshal.SizeOf(audioType) == 64, "x64 audio v3 size is 64 bytes");
foreach (var entry in new Dictionary<string, int> { ["timecode"] = 16, ["FourCC"] = 24, ["p_data"] = 32, ["channel_stride_in_bytes"] = 40, ["p_metadata"] = 48, ["timestamp"] = 56 })
    Check(Marshal.OffsetOf(audioType, entry.Key).ToInt32() == entry.Value, $"audio offset {entry.Key}");
var native = receiverType.GetNestedType("NativeMethods", BindingFlags.NonPublic)!;
var captures = native.GetMethods().Where(m => m.Name == "NDIlib_recv_capture_v3" && m.GetParameters()[2].ParameterType.IsByRef).ToArray();
Check(captures.Length == 2 && captures.All(capture => capture.GetParameters()[2].ParameterType.GetElementType() == audioType), "both capture overloads use audio v3");
Check(native.GetMethod("NDIlib_recv_free_audio_v3")!.GetParameters()[1].ParameterType.GetElementType() == audioType, "free uses audio v3");
var data = Marshal.AllocHGlobal(28);
try
{
    Marshal.Copy(new float[] { 1, 2, 3 }, 0, data, 3);
    Marshal.Copy(new float[] { 4, 5, 6 }, 0, IntPtr.Add(data, 16), 3);
    Check(Convert(Frame(data, 2, 3, 16)).SequenceEqual(new float[] { 1, 4, 2, 5, 3, 6 }), "padded stereo channels interleave correctly");
    Check(Convert(Frame(data, 1, 3, 0)).SequenceEqual(new float[] { 1, 2, 3 }), "mono with zero stride");
    Check(Convert(Frame(data, 2, 3, 4)).Length == 0, "reject overlapping channels");
    Check(Convert(Frame(data, int.MaxValue, int.MaxValue, int.MaxValue)).Length == 0, "reject overflowing dimensions");
    Check(Convert(Frame(IntPtr.Zero, 2, 3, 16)).Length == 0, "reject null data");
    Check(Convert(Frame(data, 2, 3, 16, 0)).Length == 0, "reject non-float format");
    Check(Convert(Frame(data, 2, 3, -1)).Length == 0, "reject negative stride");
}
finally { Marshal.FreeHGlobal(data); }

if (args.Contains("--native"))
{
    var discovery = assembly.GetType("OPOP.NDI.NDISourceDiscovery", true)!;
    var discover = discovery.GetMethod("DiscoverSourceNames")!;
    for (int cycle = 0; cycle < 3; cycle++)
    {
        using var sender = new NDISender($"OPOP regression {Environment.ProcessId} {cycle}");
        sender.Start(64, 36, 25);
        var sources = (IReadOnlyList<string>)discover.Invoke(null, new object[] { 500, 8 })!;
        var source = sources.FirstOrDefault(s => s.Contains(sender.Name)) ?? throw new Exception("Loopback source not discovered");
        using var receiver = (IDisposable)Activator.CreateInstance(receiverType, true)!;
        Check((bool)receiverType.GetMethod("Connect")!.Invoke(receiver, new object[] { source })!, "native receiver connects");
        var audioCapture = receiverType.GetMethod("TryCaptureAudioFrame")!;
        var videoCapture = receiverType.GetMethod("TryCaptureBgraFrameCopy")!;
        int audioFrames = 0, videoFrames = 0;
        var video = new byte[64 * 36 * 4];
        var audio = Enumerable.Repeat(0.125f, 1920 * 2).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && (audioFrames < 10 || videoFrames < 10))
        {
            sender.SendFrame(video, 64, 36);
            sender.SendAudioFrame(audio, 2, 48000);
            object?[] a = { null, 0, 0 };
            if ((bool)audioCapture.Invoke(receiver, a)!)
            {
                if ((int)a[1]! != 2 || (int)a[2]! != 48000 || ((float[])a[0]!).Any(x => Math.Abs(x - 0.125f) > 0.001f))
                    throw new Exception("Native audio payload mismatch");
                audioFrames++;
            }
            object?[] v = { null, 0, 0, 0 };
            if ((bool)videoCapture.Invoke(receiver, v)!) videoFrames++;
        }
        Check(audioFrames >= 10 && videoFrames >= 10, $"native cycle {cycle}: {audioFrames} audio, {videoFrames} video frames");
    }
    var modules = System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>().Where(m => string.Equals(m.ModuleName, "Processing.NDI.Lib.x64.dll", StringComparison.OrdinalIgnoreCase)).ToArray();
    Check(modules.Length == 1, "only one NDI runtime module loaded");
}
Console.WriteLine($"{passed} checks passed.");
