using System;
using System.Text.Json;

namespace OPOP.Core.IPC
{
    public enum IpcCommandType
    {
        Play,
        Pause,
        Stop,
        Cue,
        Seek,
        AddClip,
        ToggleInput,
        StartOutput,
        StopOutput,
        Ping,
        PlaybackStatus,
        Custom
    }

    public record IpcCommand(IpcCommandType Type, JsonElement? Payload = null);

    public record IpcResponse(bool Success, string? Message = null, JsonElement? Payload = null);
}
