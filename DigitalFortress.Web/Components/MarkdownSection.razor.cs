using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace DigitalFortress.Web.Components;

public partial class MarkdownSection : ComponentBase
{
    [Parameter]
    public MarkupString HtmlContent { get; set; }
}
