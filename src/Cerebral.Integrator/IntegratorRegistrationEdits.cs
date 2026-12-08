using System.Text.Json;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Integrator;

public sealed partial class IntegratorWindow
{
    private sealed record RegistrationEditSession(long Connection,
        Func<CommandRequest, CancellationToken, Task<CommandResult>> Dispatch, HostSettings Settings,
        bool OwnedContextAdmissionSupported);

    private Func<CommandRequest, CancellationToken, Task<CommandResult>>? registrationCommandOverride;
    private Func<FieldsDialog, bool?>? registrationDialogOverride;
    private long settingsConnectionEpoch = -1;

    private Func<CommandRequest, CancellationToken, Task<CommandResult>> RegistrationDispatch()
    {
        if (registrationCommandOverride is not null) return registrationCommandOverride;
        var capturedClient = Client;
        return (request, token) => capturedClient.CommandAsync(request.Operation, request.Arguments, request.ProfileId, token);
    }

    private async Task<RegistrationEditSession> BeginRegistrationEditAsync()
    {
        Dispatcher.VerifyAccess();
        var connection = queueConnectionEpoch;
        var dispatch = RegistrationDispatch();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await dispatch(new("settings.get", CerebralJson.Element(new { })), timeout.Token);
        if (connection != queueConnectionEpoch) throw new InvalidOperationException("The connection changed. Reopen settings on the current service.");
        if (!result.Success) throw new InvalidOperationException(result.Error ?? "Could not read the service settings.");
        // Deserialize a private snapshot: other refreshes and modal callbacks must not replace the
        // values or revision whose credentials and command arguments the owner is reviewing.
        var ownedContextAdmissionSupported = ReadOwnedContextAdmissionSupport(result.Data);
        return new(connection, dispatch, CerebralJson.Read<HostSettings>(result.Data), ownedContextAdmissionSupported);
    }

    private static JsonElement? ExactSettingsProperty(JsonElement data, string name)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The Worker returned malformed settings; reopen on a valid settings snapshot.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        JsonElement? found = null;
        foreach (var property in data.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw new InvalidOperationException("The Worker returned duplicate or ambiguous settings properties.");
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Name != name)
                throw new InvalidOperationException("The Worker returned a settings field with an unexpected name. Reopen settings on a compatible Worker.");
            found = property.Value;
        }
        return found;
    }

    private static bool ReadOwnedContextAdmissionSupport(JsonElement data)
    {
        var reported = ExactSettingsProperty(data, OwnedContextAdmissionField);
        if (reported is not { } value) return false;
        if (value.ValueKind != JsonValueKind.Null &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var limit) || limit <= 0))
            throw new InvalidOperationException("The Worker returned an invalid owned identity limit; it cannot be edited or repaired here.");
        var revision = ExactSettingsProperty(data, "revision");
        if (revision is not { } number || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetInt32(out var currentRevision) || currentRevision < 0)
            throw new InvalidOperationException("The Worker did not report an exact current settings revision.");
        return true;
    }

    private static void RequireOwnedContextAdmissionAcknowledgement(JsonElement data, int requested, int expectedRevision)
    {
        if (!ReadOwnedContextAdmissionSupport(data))
            throw new InvalidOperationException("The Worker did not confirm support for the saved owned identity limit.");
        var policy = ExactSettingsProperty(data, OwnedContextAdmissionField);
        var revision = ExactSettingsProperty(data, "revision");
        if (policy is not { } scalar || scalar.ValueKind != JsonValueKind.Number ||
            !scalar.TryGetInt32(out var limit) || limit != requested ||
            revision is not { } number || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetInt32(out var acknowledgedRevision) || acknowledgedRevision != expectedRevision)
            throw new InvalidOperationException("The Worker did not confirm the requested owned identity limit and revision. Read saved settings and reopen this editor.");
    }

    private void RequireRegistrationConnection(RegistrationEditSession session)
    {
        Dispatcher.VerifyAccess();
        if (session.Connection != queueConnectionEpoch)
            throw new InvalidOperationException("The connection changed. Reopen this registration on the current service before saving.");
    }

    private bool ShowRegistrationDialog(RegistrationEditSession session, FieldsDialog form)
    {
        RequireRegistrationConnection(session);
        var accepted = registrationDialogOverride is { } show ? show(form) : form.ShowDialog();
        // ShowDialog pumps the dispatcher, including connection changes and settings refreshes.
        RequireRegistrationConnection(session);
        return accepted == true;
    }

    private async Task CommitRegistrationEditAsync(RegistrationEditSession session)
    {
        _ = await SaveHostSettingsSnapshotAsync(session, session.Settings, CancellationToken.None);
        SetStatus("Configuration saved. Listener changes take effect after a service restart.");
    }

    private async Task<HostSettings> SaveHostSettingsSnapshotAsync(RegistrationEditSession session,
        HostSettings candidate, CancellationToken cancellationToken)
    {
        RequireRegistrationConnection(session);
        var requestedPolicy = candidate.OwnedContextAdmissionLimit;
        if (requestedPolicy is not null && !session.OwnedContextAdmissionSupported)
            throw new InvalidOperationException("This Worker has not reported support for the owned identity limit; no save was sent.");
        var expectedRevision = requestedPolicy is null ? candidate.Revision : checked(candidate.Revision + 1);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await session.Dispatch(new("settings.save", CerebralJson.Element(candidate)), timeout.Token);
        if (session.Connection != queueConnectionEpoch)
            throw new SettingsRevisionConflictException("The connection changed while this draft was saving. It was not applied to the current service; close and reopen these settings.");
        if (!result.Success)
        {
            var error = result.Error ?? "Could not save configuration.";
            if (error.StartsWith("Service settings changed while this copy was open.", StringComparison.Ordinal) ||
                error.Contains("revision conflict", StringComparison.OrdinalIgnoreCase))
                throw new SettingsRevisionConflictException(error);
            if (IsSettingsValidationError(error)) throw new SettingsDraftInvalidException(error);
            throw new InvalidOperationException(error);
        }
        // A successful transport reply alone cannot confirm a new scalar on an older Worker.
        // Fail through the existing unconfirmed-save gate before adopting any unverified snapshot.
        if (requestedPolicy is { } requested)
            RequireOwnedContextAdmissionAcknowledgement(result.Data, requested, expectedRevision);
        var saved = CerebralJson.Read<HostSettings>(result.Data);
        AdoptRegistrationSettings(saved, session.Connection);
        return saved;
    }

    private static bool IsSettingsValidationError(string error) =>
        error == "Owned-context admission limit must be positive." ||
        error.StartsWith("Invalid queue,", StringComparison.Ordinal) ||
        error.StartsWith("History limits must", StringComparison.Ordinal) ||
        error.StartsWith("Logical processor policy", StringComparison.Ordinal) ||
        error.StartsWith("Question timeout must", StringComparison.Ordinal) ||
        error.Contains(" directory must be ", StringComparison.Ordinal) ||
        error.Contains(" files must remain outside ", StringComparison.Ordinal);

    private void AdoptRegistrationSettings(HostSettings saved, long connection)
    {
        Dispatcher.VerifyAccess();
        if (connection != queueConnectionEpoch ||
            (settingsConnectionEpoch == connection && settings.Revision > saved.Revision)) return;
        settings = saved;
        settingsConnectionEpoch = connection;
        workers.ItemsSource = settings.Workers;
        RefreshModelWorkerChoices();
        if (agents.ItemsSource is IEnumerable<AgentRow> rows)
            agents.ItemsSource = rows.Select(x => x.Record).ToArray().Select(CreateAgentRow).ToList();
        executables.ItemsSource = settings.Executables;
        mcp.ItemsSource = settings.McpServers.Where(item => item.CortexNative is null).ToArray();
        background.ItemsSource = settings.BackgroundTasks;
        backgroundState.Text = settings.BackgroundTasksEnabled ? "Background work enabled" : "Background work disabled";
        RefreshSettingsSummary();
    }
}
