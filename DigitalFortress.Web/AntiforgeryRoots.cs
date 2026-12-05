using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components.Forms;

// @spec AUTH-006 DELIVERY-036
internal static class AntiforgeryRoots
{
    // Blazor discovers this service's persistent property and restores its token through reflection.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties,
        "Microsoft.AspNetCore.Components.Forms.DefaultAntiforgeryStateProvider",
        "Microsoft.AspNetCore.Components.Endpoints")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AntiforgeryRequestToken))]
    internal static void Preserve()
    {
    }
}
