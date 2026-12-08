using Cerebral.Engine.Tests;

if (args.Contains("--workflow-admission-only", StringComparer.Ordinal))
{
    if (args.Length != 2 || args[0] != "--workflow-admission-only" || !Path.IsPathFullyQualified(args[1]))
        throw new ArgumentException("Usage: --workflow-admission-only <absolute-owned-parent>");
    var checks = await WorkflowAdmissionTests.RunAsync(args[1]);
    Console.WriteLine($"Workflow admission: {checks} controlled SQLite/task checks passed; no Worker/provider/model.");
    return;
}

if (args.Length > 0 && args[0] == "--command-continuation-only")
{
    if (args.Length != 1)
    {
        Console.Error.WriteLine("Usage: --command-continuation-only");
        Environment.ExitCode = 2;
        return;
    }
    var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    const string ownedPrefix = "Cerebral.CommandContinuation-";
    var ownedName = ownedPrefix + Guid.NewGuid().ToString("N");
    var scratch = Path.GetFullPath(Path.Combine(tempParent, ownedName));
    var passed = false;
    var checks = 0;
    try
    {
        Directory.CreateDirectory(scratch);
        checks = await WorkflowCommandContinuationTests.RunAsync(scratch);
        passed = true;
    }
    catch
    {
        Console.Error.WriteLine($"Command continuation fixture failed; retained owned scratch: {scratch}");
        throw;
    }
    finally
    {
        if (passed)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Path.GetFileName(scratch) != ownedName ||
                !Guid.TryParseExact(ownedName[ownedPrefix.Length..], "N", out _) ||
                !string.Equals(Path.GetDirectoryName(scratch), tempParent, comparison) ||
                new DirectoryInfo(tempParent).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                new DirectoryInfo(scratch).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The owned continuation fixture scratch changed before cleanup.");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
    Console.WriteLine($"{checks} command continuation SQLite checks passed; synthetic handlers only.");
    return;
}

if (args.Length > 0 && args[0] == "--workflow-budget-only")
{
    if (args.Length != 1)
    {
        Console.Error.WriteLine("Usage: --workflow-budget-only");
        Environment.ExitCode = 2;
        return;
    }
    await WorkflowBudgetTests.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--prepared-feature-command-only")
{
    var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    const string ownedPrefix = "Cerebral.PreparedFeatureCommand-";
    var ownedName = ownedPrefix + Guid.NewGuid().ToString("N");
    var scratch = Path.GetFullPath(Path.Combine(tempParent, ownedName));
    var passed = false;
    var checks = 0;
    try
    {
        Directory.CreateDirectory(scratch);
        checks = await WorkflowPreparedFeatureCommandTests.RunAsync(scratch);
        passed = true;
    }
    catch
    {
        Console.Error.WriteLine($"Prepared feature-command fixture failed; retained owned scratch: {scratch}");
        throw;
    }
    finally
    {
        if (passed)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Path.GetFileName(scratch) != ownedName ||
                !Guid.TryParseExact(ownedName[ownedPrefix.Length..], "N", out _) ||
                !string.Equals(Path.GetDirectoryName(scratch), tempParent, comparison) ||
                new DirectoryInfo(tempParent).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                new DirectoryInfo(scratch).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The owned serial-command fixture scratch changed before cleanup.");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
    Console.WriteLine($"{checks} prepared feature-command SQLite checks passed; synthetic handler only, no Worker or provider effect.");
    return;
}

if (args.Length == 1 && args[0] == "--initial-host-operation-only")
{
    var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    const string ownedPrefix = "Cerebral.InitialHostOperation-";
    var ownedName = ownedPrefix + Guid.NewGuid().ToString("N");
    var scratch = Path.GetFullPath(Path.Combine(tempParent, ownedName));
    var passed = false;
    var checks = 0;
    try
    {
        Directory.CreateDirectory(scratch);
        checks = await WorkflowInitialHostOperationTests.RunAsync(scratch);
        passed = true;
    }
    catch
    {
        Console.Error.WriteLine($"Initial host-operation fixture failed; retained owned scratch: {scratch}");
        throw;
    }
    finally
    {
        if (passed)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Path.GetFileName(scratch) != ownedName ||
                !Guid.TryParseExact(ownedName[ownedPrefix.Length..], "N", out _) ||
                !string.Equals(Path.GetDirectoryName(scratch), tempParent, comparison) ||
                new DirectoryInfo(tempParent).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                new DirectoryInfo(scratch).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The owned initial fixture scratch changed before cleanup.");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
    Console.WriteLine($"{checks} initial host-operation SQLite checks passed; synthetic handler only, no Worker, provider or installed effect.");
    return;
}

if (args.Length == 1 && args[0] == "--host-commands-only")
{
    var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    const string ownedPrefix = "Cerebral.HostCommands-";
    var ownedName = ownedPrefix + Guid.NewGuid().ToString("N");
    var scratch = Path.GetFullPath(Path.Combine(tempParent, ownedName));
    var passed = false;
    var checks = 0;
    try
    {
        Directory.CreateDirectory(scratch);
        checks = await WorkflowHostCommandTests.RunAsync(scratch);
        passed = true;
    }
    catch
    {
        Console.Error.WriteLine($"Host-command fixture failed; retained owned scratch: {scratch}");
        throw;
    }
    finally
    {
        if (passed)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Path.GetFileName(scratch) != ownedName ||
                !Guid.TryParseExact(ownedName[ownedPrefix.Length..], "N", out _) ||
                !string.Equals(Path.GetDirectoryName(scratch), tempParent, comparison) ||
                new DirectoryInfo(tempParent).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                new DirectoryInfo(scratch).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The owned fixture scratch changed before cleanup.");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
    Console.WriteLine($"{checks} same-run host-command SQLite checks passed; no Worker, provider or installed effect.");
    return;
}

if (args.Length == 1 && args[0] == "--owner-message-only")
{
    var scratch = Path.Combine(Path.GetTempPath(), "Cerebral.OwnerMessage-" + Guid.NewGuid().ToString("N"));
    var checks = 0;
    try
    {
        Directory.CreateDirectory(scratch);
        WorkflowOwnerMessageTests.Run(scratch, (passed, reason) =>
        {
            if (!passed) throw new InvalidOperationException(reason);
            checks++;
        });
        Console.WriteLine($"{checks} same-run owner-message SQLite checks passed; no model, Worker or installed effect.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
    return;
}

if (args.Length == 1 && args[0] == "--workflow-activity-totals-only")
{
    var scratch = Path.Combine(Path.GetTempPath(), "Cerebral.ActivityTotals-" + Guid.NewGuid().ToString("N"));
    try
    {
        var checks = WorkflowActivityTotalsChecks.Run(scratch);
        Console.WriteLine($"{checks} workflow Activity totals checks passed; disposable SQLite fixtures; no effect, Worker, model or network execution.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
    return;
}

if (args.Length > 0 && args[0] == "--conversation-communication-only")
{
    if (args.Length != 1) throw new ArgumentException("Conversation communication fixtures take no extra arguments.");
    await ConversationCommunicationStoreTests.RunAsync();
    return;
}

if (args.Length > 0 && args[0] == "--source-bound-conversation-rename-only")
{
    if (args.Length != 1) throw new ArgumentException("Source-bound rename fixtures take no extra arguments.");
    var checks = await SourceBoundConversationRenameChecks.RunAsync();
    Console.WriteLine($"Source-bound conversation rename: {checks} temporary SQLite transaction checks.");
    return;
}

if (args.Length > 0 && args[0] == "--committed-root-user-input-only")
{
    if (args.Length != 1) throw new ArgumentException("Committed-input store fixtures take no extra arguments.");
    var checks = await CommittedRootUserInputStoreChecks.RunAsync();
    Console.WriteLine($"Committed root User input store: {checks} temporary SQLite transaction checks.");
    return;
}

if (args.Contains("--attachments-only", StringComparer.Ordinal))
{
    await AttachmentStoreTests.RunAsync();
    return;
}

if (args.Contains("--workflow-schema-only", StringComparer.Ordinal))
{
    WorkflowSchemaTests.Run();
    return;
}

if (args.Contains("--context-only", StringComparer.Ordinal))
{
    await ContextPlannerTests.RunAsync();
    return;
}

if (args.Contains("--context-provider-only", StringComparer.Ordinal))
{
    await ContextProviderTests.RunAsync();
    return;
}

if (args.Contains("--conversation-navigation-only", StringComparer.Ordinal)) { ConversationNavigationTests.Run(); return; }

if (args.Contains("--workflow-recent-only", StringComparer.Ordinal)) { WorkflowRecentTests.Run(); return; }

if (args.Contains("--workflow-active-summaries-only", StringComparer.Ordinal)) { WorkflowActiveSummaryTests.Run(); return; }
if (args.Contains("--workflow-idle-expiry-only", StringComparer.Ordinal)) { WorkflowIdleExpiryTests.Run(); return; }

if (args.Contains("--conversation-goal-only", StringComparer.Ordinal)) { ConversationGoalTests.Run(); return; }
if (args.Contains("--conversation-operations-only", StringComparer.Ordinal)) { ConversationOperationTests.Run(); return; }

if (args.Contains("--conversation-rename-only", StringComparer.Ordinal)) { ConversationRenameTests.Run(); return; }

if (args.Contains("--workflow-steering-only", StringComparer.Ordinal)) { WorkflowSteeringTests.Run(); return; }
if (args.Contains("--output-hooks-only", StringComparer.Ordinal)) { await ResponseOutputPipelineTests.RunAsync(); return; }

if (args.Contains("--checkpoint-format-only", StringComparer.Ordinal)) { CheckpointFormatTests.Run(); return; }

if (args.Contains("--workflow-store-runtime-only", StringComparer.Ordinal))
{
    await WorkflowStoreTests.RunAsync();
    await WorkflowRuntimeTests.RunAsync();
    return;
}

ConversationGoalTests.Run();
ConversationOperationTests.Run();
ConversationRenameTests.Run();
WorkflowSteeringTests.Run();
WorkflowActiveSummaryTests.Run();
WorkflowIdleExpiryTests.Run();
ConversationNavigationTests.Run();
await ContextHistoryPlacementTests.RunAsync();
WorkflowRecentTests.Run();
EventContractTests.Run();
await RoutePipelineTests.RunAsync();
await ResponseOutputPipelineTests.RunAsync();
await EventJournalTests.RunAsync();
CheckpointFormatTests.Run();
await AttachmentStoreTests.RunAsync();
await WorkflowStoreTests.RunAsync();
await WorkflowReceiptTests.RunAsync();
await WorkflowRuntimeTests.RunAsync();
WorkflowSchemaTests.Run();
await WorkflowBudgetTests.RunAsync();
await AgentHarnessTests.RunAsync();
await ContextPlannerTests.RunAsync();
await ContextProviderTests.RunAsync();
Console.WriteLine("Cerebral Engine foundation checks passed (contract/routing unit tests and local SQLite integration).");
