using System.Reflection;
using LogTide.SDK.Core;
using LogTide.SDK.Internal;
using Xunit;

namespace LogTide.SDK.Tests.Core;

public class SdkInfoTests
{
    [Fact]
    public void VersionConstantMatchesThePackageVersion()
    {
        var info = typeof(LogTideClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(SdkInfo.Version, info.Split('+')[0]);
    }
}
