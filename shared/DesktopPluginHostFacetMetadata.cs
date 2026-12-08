using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Cerebral.Packaging
{
    // Shared by the desktop host and the developer packager. This inspects metadata;
    // it neither loads plugin code nor grants support for a requested host facet.
    public static class DesktopPluginHostFacetMetadata
    {
        public const string SubmissionLifecycleHostFacet =
            "cerebral.desktop.text-entry-submission-lifecycle/1";

        public const string DependencyAvailabilityHostFacet = "dependency-availability/1";
        public const string PluginFeatureHostFacet = "plugin-feature-invocation/1";
        public const string FeatureInputHostFacet = "plugin-feature-input-snapshots/1";

        public static string[] ReadRequiredHostFacets(string assemblyPath)
        {
            var facets = new System.Collections.Generic.SortedSet<string>(StringComparer.Ordinal);
            using (var stream = File.OpenRead(assemblyPath))
            using (var executable = new PEReader(stream))
            {
                var metadata = executable.GetMetadataReader();
                foreach (var handle in metadata.TypeReferences)
                {
                    var type = metadata.GetTypeReference(handle);
                    var name = metadata.GetString(type.Name);
                    if (metadata.GetString(type.Namespace) != "Cerebral.Desktop.Plugins" ||
                        type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
                    var reference = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                    if (metadata.GetString(reference.Name) != "Cerebral.Desktop.Plugins") continue;
                    if (name == "IDesktopTextEntrySubmissionLifecyclePlugin" || name == "DesktopTextEntrySubmissionAcknowledgment")
                        facets.Add(SubmissionLifecycleHostFacet);
                    if (name == "IDesktopPluginDependencyHostV1" || name == "DesktopPluginDependencySnapshot" ||
                        name == "DesktopPluginDependencyAvailability")
                        facets.Add(DependencyAvailabilityHostFacet);
                    if (name == "IDesktopPluginFeatureHostV1" || name == "DesktopMountFeatureAction" ||
                        name.StartsWith("DesktopPluginFeature", StringComparison.Ordinal))
                        facets.Add(PluginFeatureHostFacet);
                    if (name == "IDesktopFeatureInputHostV1" || name == "DesktopMountFeatureInputAction" ||
                        name == "DesktopFeatureOriginalV1" || name.StartsWith("DesktopFeatureInput", StringComparison.Ordinal))
                    {
                        facets.Add(FeatureInputHostFacet);
                        facets.Add(PluginFeatureHostFacet);
                    }
                }
            }
            var result = new string[facets.Count]; facets.CopyTo(result); return result;
        }
    }
}
