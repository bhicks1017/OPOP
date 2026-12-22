using System;
using System.Text.Json;
using System.Threading.Tasks;
using OPOP.Core.IPC;

class Program
{
    static async Task Main()
    {
        try
        {
            using var client = new NamedPipeIpcClient("PlayoutPipe");
            var cmd = new IpcCommand(IpcCommandType.AddClip, JsonSerializer.SerializeToElement(new { path = "C:\\test.mp4" }));
            var resp = await client.SendAsync(cmd);
            Console.WriteLine($"Response: {resp?.Success} {resp?.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("IPC test failed: " + ex.Message);
        }
    }
}
