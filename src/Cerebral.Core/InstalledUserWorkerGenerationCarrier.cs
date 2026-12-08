using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebral.Core;

/// <summary>
/// Passive version-two owner-user metadata from the protected UserBindingJson value.
/// Its hashes and head path are commitments for a future bridge, not admission proof.
/// Version-one enrollment and the independent service binding retain their own parsers.
/// </summary>
public sealed record InstalledUserWorkerGenerationCarrier(int Version, string BindingId, string OwnerSid,
    string WorkerExecutable, string DataDirectory, string TransitionId, long Epoch,
    string DataIdentitySha256, string RequiredHeadSha256, string SnapshotSha256,
    string HeadDocumentSha256, string HeadPath, string DatabaseSelectionSha256,
    int MarkerFormat, int ResourceFormat)
{
    public const int CurrentVersion = 2;
    public const int MaximumDocumentBytes = 16 * 1024;
    public const int MaximumHeadPathCharacters = 4096;
    private static readonly string[] Names =
    [
        "version", "bindingId", "ownerSid", "workerExecutable", "dataDirectory",
        "transitionId", "epoch", "dataIdentitySha256", "requiredHeadSha256",
        "snapshotSha256", "headDocumentSha256", "headPath", "databaseSelectionSha256",
        "markerFormat", "resourceFormat"
    ];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8
    };

    public static InstalledUserWorkerGenerationCarrier Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is < 2 or > MaximumDocumentBytes)
            throw new InvalidDataException("The protected generation carrier is empty or oversized.");
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The protected generation carrier must be an object.");
            InstalledWorkerBinding.RejectDuplicateProperties(root);
            var fields = root.EnumerateObject().ToArray();
            if (fields.Length != Names.Length || fields.Any(field => !Names.Contains(field.Name, StringComparer.Ordinal)))
                throw new InvalidDataException("The protected generation carrier has an unsupported field set.");
            if (root.GetProperty("version").GetRawText() != "2" ||
                root.GetProperty("markerFormat").GetRawText() != "1" ||
                root.GetProperty("resourceFormat").GetRawText() != "1")
                throw new InvalidDataException("The protected generation carrier has an unsupported numeric format.");
            var rawEpoch = root.GetProperty("epoch");
            if (rawEpoch.ValueKind != JsonValueKind.Number ||
                !rawEpoch.GetRawText().All(char.IsAsciiDigit) || !rawEpoch.TryGetInt64(out var epoch) || epoch < 1)
                throw new InvalidDataException("The protected generation epoch must be a positive integer.");
            var carrier = root.Deserialize<InstalledUserWorkerGenerationCarrier>(Json)
                ?? throw new InvalidDataException("The protected generation carrier is empty.");
            carrier.Validate();
            return carrier;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The protected generation carrier is not a valid versioned document.",
                new FormatException(error.GetType().Name));
        }
    }

    public void Validate()
    {
        if (Version != CurrentVersion || Epoch < 1 || MarkerFormat != 1 || ResourceFormat != 1)
            throw new InvalidDataException("The protected generation carrier version or format is unsupported.");
        InstalledWorkerBinding.ValidateCommon(BindingId, OwnerSid, WorkerExecutable, DataDirectory);
        if (!Guid.TryParseExact(TransitionId, "N", out var transition) || transition == Guid.Empty ||
            TransitionId != transition.ToString("N"))
            throw new InvalidDataException("The protected generation transition ID is invalid.");
        Hash(DataIdentitySha256); Hash(RequiredHeadSha256); Hash(SnapshotSha256); Hash(HeadDocumentSha256);
        if (DatabaseSelectionSha256 != DatabaseLocations.MissingSelection) Hash(DatabaseSelectionSha256);
        if (string.IsNullOrWhiteSpace(HeadPath) || HeadPath.Length > MaximumHeadPathCharacters ||
            InstalledWorkerBinding.CanonicalLocalPath(HeadPath, directory: false) != HeadPath)
            throw new InvalidDataException("The protected generation head path is not canonical.");
        // The shared installed-path validator currently imposes a tighter lexical cap.
        // This type never opens the path or treats its presence as authority.
    }

    public bool Matches(RetainedGenerationFenceLocator locator) =>
        BindingId == locator.BindingId && OwnerSid == locator.OwnerSid &&
        InstalledWorkerBinding.PathEquals(WorkerExecutable, locator.WorkerExecutable, directory: false) &&
        InstalledWorkerBinding.PathEquals(DataDirectory, locator.DataDirectory, directory: true);

    private static void Hash(string? value)
    {
        if (value is null || value.Length != 64 || value.Any(character =>
            !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
            throw new InvalidDataException("The protected generation carrier requires lowercase SHA-256 values.");
    }
}
