namespace Cerebral.SetupBootstrap;

internal static class Program
{
    private static int Main(string[] arguments) =>
        InstallerCoordinator.Run(arguments, QualifiedSetup.Open);
}
