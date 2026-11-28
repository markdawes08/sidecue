using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Security;
using Sidecue.Infrastructure.Tests.Transcripts;

namespace Sidecue.Infrastructure.Tests;

internal sealed class EncryptedTestDatabase : IDisposable
{
    private readonly DirectoryInfo sandbox;

    internal EncryptedTestDatabase()
    {
        string nativePath = Environment.GetEnvironmentVariable(SqlCipherFactAttribute.NativePathVariable)
            ?? throw new InvalidOperationException("The reviewed SQLCipher test DLL must be configured.");
        sandbox = Directory.CreateTempSubdirectory("sidecue-store-test-");
        Paths = SidecueDataPaths.ForRoot(Path.Combine(sandbox.FullName, "store"));
        Store = new EncryptedDatabaseStore(Paths, nativePath);
    }

    internal EncryptedDatabaseStore Store { get; }
    internal SidecueDataPaths Paths { get; }

    public void Dispose()
    {
        if (Directory.Exists(Paths.RootDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(Paths.RootDirectory))
            {
                File.Delete(file);
            }
            Directory.Delete(Paths.RootDirectory);
        }
        sandbox.Delete();
    }
}
