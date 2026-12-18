namespace LogTide.SDK.Internal;

/// <summary>
/// SDK identity: the one place the version is stated in code. It must match
/// the &lt;Version&gt; in LogTide.SDK.csproj (a test checks it).
/// </summary>
public static class SdkInfo
{
    /// <summary>NuGet package name, also the instrumentation scope name.</summary>
    public const string PackageName = "LogTide.SDK";

    /// <summary>Package version.</summary>
    public const string Version = "0.10.0";
}
