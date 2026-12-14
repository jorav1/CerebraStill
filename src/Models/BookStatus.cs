namespace CerebraStill.Models;

/// <summary>
/// Lifecycle state of an imported book before/through pipeline processing.
/// Minimal set per the foundation ticket — extend only when a later ticket defines more states.
/// </summary>
public enum BookStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3,
}
