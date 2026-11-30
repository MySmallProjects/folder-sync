namespace FolderSyncEr.EndToEndTests.Harness;

/// <summary>
/// xUnit Trait category names so test suites can be filtered via:
/// dotnet test --filter "Category=Conflicts"
/// </summary>
public static class TestCategories
{
    public const string CoreSync = "CoreSync";
    public const string FileTypesAndEdgeCases = "FileTypesAndEdgeCases";
    public const string NetworkFaults = "NetworkFaults";
    public const string OfflineAndReconnect = "OfflineAndReconnect";
    public const string Conflicts = "Conflicts";
    public const string TimingAndTimestamps = "TimingAndTimestamps";
    public const string TrashAndRestore = "TrashAndRestore";
}
