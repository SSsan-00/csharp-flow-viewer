namespace Flow.Tests;

internal static class RazorHandlerFixture
{
    internal const string Imports = """
        @addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers
        @using Example.Other
        """;

    internal static string Page(string pageNamespace, string modelName) => $$"""
        @page
        @namespace {{pageNamespace}}
        @model {{modelName}}
        <form method="post">
            <button asp-page-handler="Save">Save</button>
            <button asp-page-handler="Override">Override</button>
            <button asp-page-handler="Ignored">Ignored</button>
            <button asp-page-handler="InheritedIgnored">InheritedIgnored</button>
            <button asp-page-handler="Private">Private</button>
            <button asp-page-handler="Static">Static</button>
        </form>
        """;

    internal static Dictionary<string, string> Sources() => new()
    {
        ["BaseHandlers.cs"] = """
            using Microsoft.AspNetCore.Mvc.RazorPages;
            namespace Example.Pages;
            public class BaseHandlers : PageModel
            {
                public void OnPostSave() { }
                public virtual void OnPostOverride() { }
                [NonHandler] public void OnPostIgnored() { }
                [NonHandler] public virtual void OnPostInheritedIgnored() { }
                private void OnPostPrivate() { }
                public static void OnPostStatic() { }
            }
            """,
        ["Order.cshtml.cs"] = """
            namespace Example.Pages;
            public class OrderModel : BaseHandlers
            {
                public override void OnPostOverride() { }
                // The base NonHandler attribute also applies to this override.
                public override void OnPostInheritedIgnored() { }
            }
            """,
        ["OtherModels.cs"] = """
            namespace Example { public class OrderModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel { } }
            namespace Example.Other { public class OrderModel : Microsoft.AspNetCore.Mvc.RazorPages.PageModel { } }
            """
    };
}
