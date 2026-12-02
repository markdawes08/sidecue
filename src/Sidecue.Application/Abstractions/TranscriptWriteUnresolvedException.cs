namespace Sidecue.Application.Abstractions;

/// <summary>A transcript write has no confirmed durable outcome at the drain deadline.</summary>
public sealed class TranscriptWriteUnresolvedException : Exception
{
    public TranscriptWriteUnresolvedException() : base("A transcript write remains unresolved after the drain deadline.") { }
}
