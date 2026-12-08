using Cerebral.Client;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed class RetainedGenerationEntryDeniedException : UnauthorizedAccessException
{
    internal RetainedGenerationEntryDeniedException() : base("retained_generation_bridge_required") { }
}

/// <summary>
/// First, nonenabling transition gate. Every production entry takes its own protected
/// observation; a caller-supplied absence or an old service binding grants nothing.
/// </summary>
internal static class RetainedGenerationEntryGate
{
    internal static void RequireInstalledUser() => RequireObserved(selectedDataRoot: null, boundUserRoute: true);
    internal static void RequireSelectedDataRoot(string dataRoot) => RequireObserved(dataRoot, boundUserRoute: false);
    internal static void RequireUnknownTarget() => RequireObserved(selectedDataRoot: null, boundUserRoute: false);

    private static void RequireObserved(string? selectedDataRoot, bool boundUserRoute)
    {
        if (!OperatingSystem.IsWindows()) return; // The protected locator is Windows-only.
        InstalledUserWorkerFenceObservation observation;
        try { observation = InstalledWorkerBindingStore.ReadRegisteredUserFence(
            includeServiceWithoutLocator: !boundUserRoute); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException)
        { throw new RetainedGenerationEntryDeniedException(); }
        RequireObservation(observation, selectedDataRoot, boundUserRoute);
    }

    // Pure fixture seam. Production never accepts a supplied observation.
    internal static void RequireObservation(InstalledUserWorkerFenceObservation observation,
        string? selectedDataRoot, bool boundUserRoute)
    {
        ArgumentNullException.ThrowIfNull(observation);
        try
        {
            observation.UserBinding?.Validate();
            if (!boundUserRoute) observation.ServiceBinding?.Validate();
            var locator = observation.Locator;
            var required = observation.RequiredGeneration;
            if (required is not null)
            {
                required.Validate();
                if (observation.UserBinding is not null) throw new RetainedGenerationEntryDeniedException();
                if (locator is not null)
                {
                    locator.Validate();
                    if (!required.Matches(locator)) throw new RetainedGenerationEntryDeniedException();
                }
                // A matching protected notice and v2 carrier are still only metadata.
                // Head, owner, database, Engine and effect bridges are not admitted here.
                throw new RetainedGenerationEntryDeniedException();
            }
            if (locator is null) return; // Parsed clean v1 or true absence; route prerequisites remain separate.
            locator.Validate();
            var user = observation.UserBinding;
            if (user is null || !locator.Matches(user)) throw new RetainedGenerationEntryDeniedException();
            user.Validate();
            if (boundUserRoute || selectedDataRoot is null ||
                InstalledWorkerBinding.PathEquals(selectedDataRoot, locator.DataDirectory, directory: true))
                throw new RetainedGenerationEntryDeniedException();
            // Even an independently protected service binding at a different path does
            // not prove physical separation from the owner-user data root. This first
            // refusal layer has no held directory identity and cannot admit the target.
            var service = observation.ServiceBinding;
            service?.Validate();
            throw new RetainedGenerationEntryDeniedException();
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        { throw new RetainedGenerationEntryDeniedException(); }
    }
}
