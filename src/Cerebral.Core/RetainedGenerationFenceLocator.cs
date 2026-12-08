using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebral.Core;

/// <summary>
/// Protected enrollment-side notice that a retained-generation transition has begun.
/// This document never admits an epoch or supplies a head: current hosts refuse it until
/// the separately reviewed v2 bridge can validate the rollback-independent head.
/// </summary>
public sealed record RetainedGenerationFenceLocator(int Version, string BindingId, string OwnerSid,
    string WorkerExecutable, string DataDirectory, string State)
{
    public const int CurrentVersion = 1;
    public const int MaximumDocumentBytes = 16 * 1024;
    public const string Pending = "pending";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8
    };

    public static RetainedGenerationFenceLocator Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is < 2 or > MaximumDocumentBytes)
            throw new InvalidDataException("Retained-generation locator is empty or oversized.");
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            InstalledWorkerBinding.RejectDuplicateProperties(document.RootElement);
            var locator = document.RootElement.Deserialize<RetainedGenerationFenceLocator>(Json)
                ?? throw new InvalidDataException("Retained-generation locator is empty.");
            locator.Validate();
            return locator;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Retained-generation locator is not a valid versioned document.",
                new FormatException(error.GetType().Name));
        }
    }

    public void Validate()
    {
        if (Version != CurrentVersion || State != Pending)
            throw new InvalidDataException("Retained-generation locator version or state is unsupported.");
        InstalledWorkerBinding.ValidateCommon(BindingId, OwnerSid, WorkerExecutable, DataDirectory);
    }

    public bool Matches(InstalledUserWorkerBinding binding) =>
        BindingId == binding.BindingId && OwnerSid == binding.OwnerSid &&
        InstalledWorkerBinding.PathEquals(WorkerExecutable, binding.WorkerExecutable, directory: false) &&
        InstalledWorkerBinding.PathEquals(DataDirectory, binding.DataDirectory, directory: true);
}
