using Pact.Infrastructure.Platform;

namespace Pact.Infrastructure.Tests.Platform;

public sealed class AgyCliTests
{
	[Test]
	public void MetadataCommandsUsePlatformBinaryOrExplicitNativePath()
	{
		var name = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
		var path = Path.Combine(Path.GetTempPath(), name);
		AgyCli.ResolveExecutable(null).ShouldBe(name);
		AgyCli.ResolveExecutable("agy").ShouldBe(name);
		AgyCli.ResolveExecutable(path).ShouldBe(path);
		AgyCli.ResolveExecutable(path + ".wrapper").ShouldBe(name);
	}
}
