namespace Schemata.Dispatch;

/// <summary>A cold stream request. Payloads must remain unchanged while enumerations are active.</summary>
public interface IStreamRequest<out TItem>;
