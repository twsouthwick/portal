using System.Diagnostics.CodeAnalysis;

// @spec DELIVERY-036
[assembly: UnconditionalSuppressMessage(
    "Trimming",
    "IL2110",
    Scope = "member",
    Target = "M:DigitalFortress.Web.Components.Routes.BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder)",
    Justification = "The generated Router only uses its component parameters statically; NotFoundPage is not configured.")]

// @spec DELIVERY-036
internal static class ComponentRoots
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DigitalFortress.Web.Components.Pages.Error))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DigitalFortress.Web.Components.Pages.Home))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DigitalFortress.Web.Components.Pages.SignedOut))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DigitalFortress.Web.Components.Layout.MainLayout))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DigitalFortress.Web.Components.Layout.SignedOutLayout))]
    // Blazor discovers this service's persistent property and restores its token through reflection.
    // @spec AUTH-006
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties,
        "Microsoft.AspNetCore.Components.Forms.DefaultAntiforgeryStateProvider",
        "Microsoft.AspNetCore.Components.Endpoints")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Microsoft.AspNetCore.Components.Forms.AntiforgeryRequestToken))]
    internal static void PreserveRoutedComponents()
    {
    }
}
