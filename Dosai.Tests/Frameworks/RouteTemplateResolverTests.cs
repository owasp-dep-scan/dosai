using Depscan.Frameworks;
using Xunit;

namespace Dosai.Tests.Frameworks;

public class RouteTemplateResolverTests
{
    private static RouteTokenValues Tokens(string? controller = null, string? action = null, string? area = null) => new() { Controller = controller, Action = action, Area = area };

    public static TheoryData<string?, string?, string> CombineCases => new()
    {
        // Class route + method route
        { "api/orders", "{id}", "api/orders/{id}" },
        // Method only
        { null, "health", "health" },
        { "", "health", "health" },
        // Class only
        { "api/orders", null, "api/orders" },
        { "api/orders", "", "api/orders" },
        // Nothing at all
        { null, null, "" },
        // Absolute method route overrides class route (ASP.NET override semantics)
        { "api/orders", "/admin/list", "/admin/list" },
        { "api/orders", "~/admin/list", "/admin/list" },
        { "api/orders", "~/", "/" },
        // A leading "/" on the method route is an absolute override, even when the class route ends with "/"
        { "api/", "/orders", "/orders" },
        { "api//orders", "{id}", "api//orders/{id}" }
    };

    [Theory]
    [MemberData(nameof(CombineCases))]
    public void Combine_ImplementsAspNetOverrideSemantics(string? classRoute, string? methodRoute, string expected)
    {
        Assert.Equal(expected, RouteTemplateResolver.Combine(classRoute, methodRoute));
    }

    [Fact]
    public void Combine_AbsoluteMethodRouteDiscardsClassRoute()
    {
        // ASP.NET: a method template starting with '/' or '~/' replaces, not appends. The old
        // CombineRoutes blindly concatenated, producing "api/orders//admin/list".
        Assert.Equal("/admin/list", RouteTemplateResolver.Combine("api/orders", "/admin/list"));
        Assert.Equal("/admin/list", RouteTemplateResolver.Combine("api/orders", "~/admin/list"));
    }

    [Fact]
    public void Resolve_ControllerToken_SubstitutesClassName()
    {
        var resolved = RouteTemplateResolver.Resolve("api/[controller]", Tokens(controller: "WeatherForecast"));
        Assert.Equal("/api/WeatherForecast", resolved.Path);
        Assert.Equal(["controller"], resolved.Tokens);
        Assert.False(resolved.HasUnresolvedTokens);
    }

    [Fact]
    public void Resolve_TokensAreCaseInsensitiveButValuesPreserveCasing()
    {
        var resolved = RouteTemplateResolver.Resolve("api/[Controller]/[Action]", Tokens(controller: "WeatherForecast", action: "Get"));
        Assert.Equal("/api/WeatherForecast/Get", resolved.Path);
        Assert.Contains("controller", resolved.Tokens);
        Assert.Contains("action", resolved.Tokens);
    }

    [Fact]
    public void Resolve_ActionToken_SubstitutesActionName()
    {
        var resolved = RouteTemplateResolver.Resolve("api/[controller]/[action]", Tokens(controller: "Orders", action: "List"));
        Assert.Equal("/api/Orders/List", resolved.Path);
    }

    [Fact]
    public void Resolve_AreaToken_SubstitutesArea()
    {
        var resolved = RouteTemplateResolver.Resolve("[area]/[controller]", Tokens(area: "Admin", controller: "Users"));
        Assert.Equal("/Admin/Users", resolved.Path);
    }

    [Fact]
    public void Resolve_UnresolvedToken_LeavesPathNullAndFlagsLowConfidence()
    {
        var resolved = RouteTemplateResolver.Resolve("api/[controller]/list", Tokens(action: "list"));
        Assert.Null(resolved.Path);
        Assert.True(resolved.HasUnresolvedTokens);
        Assert.Equal("low", resolved.Confidence);
        // Template text stays verbatim for humans and diffing.
        Assert.Equal(["controller"], resolved.Tokens);
    }

    [Fact]
    public void Resolve_NullTemplate_ProducesNullPath()
    {
        var resolved = RouteTemplateResolver.Resolve(null);
        Assert.Null(resolved.Path);
        Assert.Empty(resolved.Parameters);
    }

    [Fact]
    public void Resolve_EmptyTemplate_ProducesRootPath()
    {
        // [Route("")] means the controller root.
        var resolved = RouteTemplateResolver.Resolve("");
        Assert.Equal("/", resolved.Path);
    }

    [Fact]
    public void Resolve_ConstraintIsStrippedFromPathButRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("api/orders/{id:int:min(1)}");
        Assert.Equal("/api/orders/{id}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal("id", parameter.Name);
        Assert.Equal(["int", "min(1)"], parameter.Constraints);
        Assert.False(parameter.Optional);
    }

    [Fact]
    public void Resolve_OptionalMarkerIsStrippedFromPathButRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("api/orders/{id?}");
        Assert.Equal("/api/orders/{id}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.True(parameter.Optional);
    }

    [Fact]
    public void Resolve_OptionalMarkerAfterConstraintsIsRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("api/orders/{id:int?}");
        Assert.Equal("/api/orders/{id}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal(["int"], parameter.Constraints);
        Assert.True(parameter.Optional);
    }

    [Fact]
    public void Resolve_DefaultValueIsStrippedFromPathButRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("pages/{page=1}");
        Assert.Equal("/pages/{page}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal("1", parameter.DefaultValue);
        Assert.Equal([], parameter.Constraints);
    }

    [Fact]
    public void Resolve_ConstraintsAndDefaultTogether()
    {
        var resolved = RouteTemplateResolver.Resolve("pages/{page:int=1}");
        Assert.Equal("/pages/{page}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal(["int"], parameter.Constraints);
        Assert.Equal("1", parameter.DefaultValue);
    }

    [Fact]
    public void Resolve_SingleStarCatchAllIsRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("files/{*path}");
        Assert.Equal("/files/{path}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.True(parameter.CatchAll);
    }

    [Fact]
    public void Resolve_DoubleStarCatchAllIsRecorded()
    {
        var resolved = RouteTemplateResolver.Resolve("files/{**path}");
        Assert.Equal("/files/{path}", resolved.Path);
        Assert.True(Assert.Single(resolved.Parameters).CatchAll);
    }

    [Fact]
    public void Resolve_RegexConstraintWithoutBraces()
    {
        var resolved = RouteTemplateResolver.Resolve(@"api/{id:regex(^\d+$)}");
        Assert.Equal("/api/{id}", resolved.Path);
        Assert.Equal([@"regex(^\d+$)"], Assert.Single(resolved.Parameters).Constraints);
    }

    [Fact]
    public void Resolve_RegexConstraintWithNestedBracesAndBraceQuantifier()
    {
        // The brace inside parentheses must not terminate the parameter; this needs a real
        // tokenizer, not a naive regex.
        var resolved = RouteTemplateResolver.Resolve(@"api/{id:regex(^\d{2,3}$)}");
        Assert.Equal("/api/{id}", resolved.Path);
        Assert.Equal([@"regex(^\d{2,3}$)"], Assert.Single(resolved.Parameters).Constraints);
    }

    [Fact]
    public void Resolve_RegexConstraintWithBraceInsideCharacterClass()
    {
        var resolved = RouteTemplateResolver.Resolve(@"api/{code:regex(a{2})}");
        Assert.Equal("/api/{code}", resolved.Path);
        Assert.Equal(["regex(a{2})"], Assert.Single(resolved.Parameters).Constraints);
    }

    [Fact]
    public void Resolve_RegexConstraintWithColonInsideParensDoesNotSplit()
    {
        var resolved = RouteTemplateResolver.Resolve(@"api/{time:regex((\d+):(\d+))}");
        Assert.Equal("/api/{time}", resolved.Path);
        Assert.Equal([@"regex((\d+):(\d+))"], Assert.Single(resolved.Parameters).Constraints);
    }

    [Fact]
    public void Resolve_CatchAllMidTemplateDoesNotCrash()
    {
        // Invalid in ASP.NET (catch-all must be last) but analysis must never throw.
        var resolved = RouteTemplateResolver.Resolve("files/{*path}/detail");
        Assert.Equal("/files/{path}/detail", resolved.Path);
        Assert.True(Assert.Single(resolved.Parameters).CatchAll);
    }

    [Fact]
    public void Resolve_UnbalancedOpeningBraceDoesNotCrash()
    {
        var resolved = RouteTemplateResolver.Resolve("api/{id");
        Assert.NotNull(resolved.Path);
        Assert.True(resolved.HasMalformedSegment);
        Assert.Equal("medium", resolved.Confidence);
    }

    [Fact]
    public void Resolve_UnbalancedClosingBraceDoesNotCrash()
    {
        var resolved = RouteTemplateResolver.Resolve("api/id}");
        Assert.True(resolved.HasMalformedSegment);
    }

    [Fact]
    public void Resolve_EmptyParameterSegmentIsTreatedAsLiteral()
    {
        var resolved = RouteTemplateResolver.Resolve("api/{}");
        Assert.True(resolved.HasMalformedSegment);
    }

    [Fact]
    public void Resolve_LiteralTemplatePassesThroughWithLeadingSlash()
    {
        var resolved = RouteTemplateResolver.Resolve("health/status");
        Assert.Equal("/health/status", resolved.Path);
        Assert.Empty(resolved.Parameters);
        Assert.Equal("high", resolved.Confidence);
    }

    [Fact]
    public void Resolve_DuplicateAndTrailingSlashesCollapse()
    {
        var resolved = RouteTemplateResolver.Resolve("api//orders/");
        Assert.Equal("/api/orders", resolved.Path);
    }

    [Fact]
    public void Resolve_UnicodeSegmentNamesSurvive()
    {
        var resolved = RouteTemplateResolver.Resolve("kunden/überblick/{id}");
        Assert.Equal("/kunden/überblick/{id}", resolved.Path);
    }

    [Fact]
    public void Resolve_MultipleParametersAllRecordedInOrder()
    {
        var resolved = RouteTemplateResolver.Resolve("shop/{controller}/{action}/{id:int?}");
        Assert.Equal("/shop/{controller}/{action}/{id}", resolved.Path);
        Assert.Equal(3, resolved.Parameters.Count);
        Assert.Equal("controller", resolved.Parameters[0].Name);
        Assert.Equal("action", resolved.Parameters[1].Name);
        Assert.Equal("id", resolved.Parameters[2].Name);
        Assert.True(resolved.Parameters[2].Optional);
    }

    [Fact]
    public void Resolve_ControllerAndActionTokensInsideLargerSegments()
    {
        var resolved = RouteTemplateResolver.Resolve("v1/[controller]-items/[action]-all", Tokens(controller: "Orders", action: "List"));
        Assert.Equal("/v1/Orders-items/List-all", resolved.Path);
    }

    [Fact]
    public void ActionName_StripsAsyncSuffix()
    {
        // ASP.NET Core removes the Async suffix from action names by default
        // (SuppressAsyncSuffixInActionNames defaults to false).
        Assert.Equal("List", RouteTemplateResolver.ActionName("ListAsync"));
        Assert.Equal("Get", RouteTemplateResolver.ActionName("Get"));
        Assert.Equal("Async", RouteTemplateResolver.ActionName("Async"));
    }

    [Fact]
    public void ControllerName_StripsControllerSuffix()
    {
        Assert.Equal("WeatherForecast", RouteTemplateResolver.ControllerName("WeatherForecastController"));
        Assert.Equal("HomeController2", RouteTemplateResolver.ControllerName("HomeController2"));
        Assert.Equal("Plain", RouteTemplateResolver.ControllerName("Plain"));
    }

    [Fact]
    public void ExpandConventional_ReplacesControllerAndAction()
    {
        var resolved = RouteTemplateResolver.ExpandConventional("{controller=Home}/{action=Index}/{id?}", "Orders", "List")!;
        // Parameter segments stay verbatim, the shape ASP.NET serves (issue #143's ground truth).
        Assert.Equal("/Orders/List/{id?}", resolved.Path);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal("id", parameter.Name);
        Assert.True(parameter.Optional);
    }

    [Fact]
    public void ExpandConventional_FallsBackToDefaultsWhenActionMissing()
    {
        var resolved = RouteTemplateResolver.ExpandConventional("{controller=Home}/{action=Index}", "Orders", null)!;
        Assert.Equal("/Orders/Index", resolved.Path);
    }

    [Fact]
    public void ExpandConventional_ControllerDefaultUsedWhenValueMissing()
    {
        var resolved = RouteTemplateResolver.ExpandConventional("{controller=Home}/{action=Index}", null, "About")!;
        Assert.Equal("/Home/About", resolved.Path);
    }

    [Fact]
    public void ExpandConventional_NoValues_ProducesNothing()
    {
        var resolved = RouteTemplateResolver.ExpandConventional("{controller=Home}/{action=Index}", null, null)!;
        Assert.Null(resolved.Path);
    }

    [Fact]
    public void ExpandConventional_ConstraintsOnControllerSegmentAreIgnored()
    {
        var resolved = RouteTemplateResolver.ExpandConventional("{controller:alpha}/{id:int}", "Orders", "List")!;
        Assert.Equal("/Orders/{id:int}", resolved.Path);
    }

    // The required-value test of ASP.NET's RoutePatternTransformer: a parameter accepts any
    // value, a registration default pins its key, and a default for any other key does not
    // constrain the match.
    [Theory]
    [InlineData("{controller=Home}/{action=Index}/{id?}", null, "Shop", "List", null, false, true)]
    [InlineData("{controller=Home}/{action=Index}/{id?}", null, "Shop", "List", null, true, true)]
    [InlineData("{controller=Home}/{action=Index}/{id?}", null, "Panel", "Index", "Admin", true, false)]
    [InlineData("{area:exists}/{controller}/{action}", null, "Panel", "Index", "Admin", true, true)]
    [InlineData("{area:exists}/{controller}/{action}", null, "Shop", "List", null, true, false)]
    [InlineData("adm/{controller}/{action}", "area=admin", "Panel", "Index", "Admin", true, true)]
    [InlineData("adm/{controller}/{action}", "area=Admin", "Chart", "Index", "Reports", true, false)]
    [InlineData("adm/{controller}/{action}", "area=Admin", "Shop", "List", null, true, false)]
    [InlineData("adm/{controller}/{action}", "area=Admin;foo=bar", "Panel", "Index", "Admin", true, true)]
    [InlineData("{controller}/{action}", "foo=bar", "Shop", "List", null, false, true)]
    [InlineData("blog/{action}", "controller=Blog", "Blog", "Index", null, false, true)]
    [InlineData("blog/{action}", "controller=Blog", "Shop", "List", null, false, false)]
    [InlineData("detail/{controller}/{id}", "action=Detail", "Shop", "List", null, false, false)]
    public void ConventionalRouteAccepts_TestsTheRequiredRouteValues(string pattern, string? defaults, string controller, string action, string? area, bool areaIsRequiredValue, bool expected)
    {
        var values = (defaults ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('='))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expected, RouteTemplateResolver.ConventionalRouteAccepts(pattern, values, controller, action, area, areaIsRequiredValue));
    }

    [Fact]
    public void NormalizePrefix_RootsAndTrims()
    {
        Assert.Equal("/api", RouteTemplateResolver.NormalizePrefix("api"));
        Assert.Equal("/api", RouteTemplateResolver.NormalizePrefix("/api/"));
        Assert.Equal("/api", RouteTemplateResolver.NormalizePrefix("~/api"));
        Assert.Equal("", RouteTemplateResolver.NormalizePrefix(null));
    }

    [Fact]
    public void Resolve_IsReproducibleAcrossCalls()
    {
        var first = RouteTemplateResolver.Resolve("api/[controller]/{id:int}", Tokens(controller: "Orders"));
        var second = RouteTemplateResolver.Resolve("api/[controller]/{id:int}", Tokens(controller: "Orders"));
        Assert.Equal(first.Path, second.Path);
        Assert.Equal(first.Parameters.Count, second.Parameters.Count);
    }

    [Fact]
    public void Resolve_LiteralPrefixedParameter_StripsConstraintAndRecordsParameter()
    {
        // URL segment versioning: "v{version:apiVersion}" is a literal plus a constrained
        // parameter, not a malformed segment.
        var resolved = RouteTemplateResolver.Resolve("v{version:apiVersion}/[controller]", Tokens(controller: "Orders"));
        Assert.Equal("/v{version}/Orders", resolved.Path);
        Assert.Equal("v{version}/Orders", resolved.NormalizedTemplate);
        var parameter = Assert.Single(resolved.Parameters);
        Assert.Equal("version", parameter.Name);
        Assert.Equal(["apiVersion"], parameter.Constraints);
        Assert.Equal(["controller"], resolved.Tokens);
        Assert.False(resolved.HasMalformedSegment);
        Assert.Equal("high", resolved.Confidence);
    }

    [Fact]
    public void Resolve_MultipleEmbeddedParameters_AreEachNormalized()
    {
        var resolved = RouteTemplateResolver.Resolve("{language}-{culture}/items");
        Assert.Equal("/{language}-{culture}/items", resolved.Path);
        Assert.Equal(2, resolved.Parameters.Count);
        Assert.Contains(resolved.Parameters, parameter => parameter.Name == "language");
        Assert.Contains(resolved.Parameters, parameter => parameter.Name == "culture");
    }

    [Fact]
    public void Resolve_UnbalancedEmbeddedParameter_StaysVerbatimAndFlagsMalformed()
    {
        var resolved = RouteTemplateResolver.Resolve("v{version/orders");
        Assert.Equal("/v{version/orders", resolved.Path);
        Assert.True(resolved.HasMalformedSegment);
        Assert.Equal("medium", resolved.Confidence);
    }

    [Fact]
    public void SubstituteParameter_ReplacesValueAndDropsParameter()
    {
        var resolved = RouteTemplateResolver.Resolve("v{version:apiVersion}/[controller]", Tokens(controller: "Orders"));
        var substituted = RouteTemplateResolver.SubstituteParameter(resolved, "version", "2.0");
        Assert.Equal("/v2.0/Orders", substituted.Path);
        Assert.Equal("v2.0/Orders", substituted.NormalizedTemplate);
        Assert.Empty(substituted.Parameters);
        // The original resolved template is untouched.
        Assert.Equal("/v{version}/Orders", resolved.Path);
    }

    [Fact]
    public void SubstituteParameter_UnknownParameter_IsNoOp()
    {
        var resolved = RouteTemplateResolver.Resolve("orders/{id}", Tokens(controller: "Orders"));
        var substituted = RouteTemplateResolver.SubstituteParameter(resolved, "version", "2.0");
        Assert.Equal(resolved.Path, substituted.Path);
        Assert.Single(substituted.Parameters);
    }
}
