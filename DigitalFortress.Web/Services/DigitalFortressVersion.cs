using System.Reflection;

namespace DigitalFortress.Web.Services;

/// <summary>
/// The DigitalFortress.Web version shown in the footer and the manifest <c>Digital-Fortress-Version</c> header.
/// </summary>
/// @spec UX-012 AUTH-023
public sealed class DigitalFortressVersion(string informationalVersion)
{
    public const string HeaderName = "Digital-Fortress-Version";

    public string Value { get; } = informationalVersion.Split('+', 2)[0];

    public static DigitalFortressVersion FromAssembly(Assembly assembly) =>
        new(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0");
}
