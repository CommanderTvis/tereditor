namespace Tereditor.A2ui;

/// <summary>How a component property or function argument is typed on the wire.</summary>
public enum A2uiKind
{
    DynamicString,
    DynamicNumber,
    DynamicBoolean,
    DynamicStringList,
    DynamicValue,
    /// <summary>Any value (the schema gives no type).</summary>
    Any,
    Child,
    ChildList,
    Action,
    /// <summary>A literal string from <see cref="A2uiProperty.Values"/>.</summary>
    Enum,
    Number,
    Integer,
    Boolean,
    String,
    /// <summary>Icon.name: a known icon name, an {svgPath} object, or a binding.</summary>
    IconName,
    /// <summary>Tabs.tabs: [{title: DynamicString, child: ComponentId}], at least one.</summary>
    Tabs,
    /// <summary>ChoicePicker.options: [{label: DynamicString, value: string}].</summary>
    Options,
    /// <summary>A URL argument: a string URI, a binding or a call.</summary>
    Url,
    /// <summary>A list of DynamicBoolean (and, or), at least two.</summary>
    BooleanList
}

/// <summary>One property of a catalog component, or one argument of a catalog function.</summary>
public sealed record A2uiProperty(string Name, A2uiKind Kind, bool Required = false, string[]? Values = null, string? Default = null);

/// <summary>A component the catalog defines: its properties and whether it takes @checks.</summary>
public sealed record A2uiComponentDef(string Name, IReadOnlyList<A2uiProperty> Properties, bool Checkable = false)
{
    public A2uiProperty? Property(string name) => Properties.FirstOrDefault(property => property.Name == name);
}

/// <summary>A function the catalog defines: its arguments and its declared interface.</summary>
public sealed record A2uiFunctionDef(string Name, string ReturnType, IReadOnlyList<A2uiProperty> Arguments, string AllowedCallers = "rendererOnly", bool RequiresUserActivation = false)
{
    public A2uiProperty? Argument(string name) => Arguments.FirstOrDefault(argument => argument.Name == name);
}

/// <summary>A catalog: its id, its components and its functions. The renderer implements exactly the basic catalog.</summary>
public sealed record A2uiCatalog(string CatalogId, string ProtocolVersion, IReadOnlyDictionary<string, A2uiComponentDef> Components, IReadOnlyDictionary<string, A2uiFunctionDef> Functions)
{
    /// <summary>The icon names Icon.name may take.</summary>
    public static readonly IReadOnlyList<string> IconNames =
    [
        "accountCircle", "add", "arrowBack", "arrowForward", "attachFile", "calendarToday", "call", "camera", "check", "close", "delete", "download", "edit", "event",
        "error", "fastForward", "favorite", "favoriteOff", "folder", "help", "home", "info", "locationOn", "lock", "lockOpen", "mail", "menu", "moreVert", "moreHoriz",
        "notificationsOff", "notifications", "pause", "payment", "person", "phone", "photo", "play", "print", "refresh", "rewind", "search", "send", "settings", "share",
        "shoppingCart", "skipNext", "skipPrevious", "star", "starHalf", "starOff", "stop", "upload", "visibility", "visibilityOff", "volumeDown", "volumeMute", "volumeOff",
        "volumeUp", "warning"
    ];

    private static readonly A2uiProperty Weight = new("weight", A2uiKind.Number);
    private static readonly string[] Justify = ["start", "center", "end", "spaceBetween", "spaceAround", "spaceEvenly", "stretch"];
    private static readonly string[] Align = ["start", "center", "end", "stretch"];

    private static A2uiComponentDef Component(string name, bool checkable, params A2uiProperty[] properties) => new(name, [.. properties, Weight], checkable);

    private static A2uiFunctionDef Function(string name, string returnType, params A2uiProperty[] arguments) => new(name, returnType, arguments);

    /// <summary>The v1.0 basic catalog: 18 components and 14 functions (plus the catalogless @index system function).</summary>
    public static readonly A2uiCatalog Basic = new(A2uiProtocol.BasicCatalogId, A2uiProtocol.Version,
        new[]
        {
            Component("Text", false, new("text", A2uiKind.DynamicString, true), new("variant", A2uiKind.Enum, false, ["caption", "body"], "body")),
            Component("Image", false, new("url", A2uiKind.DynamicString, true), new("description", A2uiKind.DynamicString),
                new("fit", A2uiKind.Enum, false, ["contain", "cover", "fill", "none", "scaleDown"], "fill"),
                new("variant", A2uiKind.Enum, false, ["icon", "avatar", "smallFeature", "mediumFeature", "largeFeature", "header"], "mediumFeature")),
            Component("Icon", false, new A2uiProperty("name", A2uiKind.IconName, true)),
            Component("Video", false, new("url", A2uiKind.DynamicString, true), new("posterUrl", A2uiKind.DynamicString)),
            Component("AudioPlayer", false, new("url", A2uiKind.DynamicString, true), new("description", A2uiKind.DynamicString)),
            Component("Row", false, new("children", A2uiKind.ChildList, true), new("justify", A2uiKind.Enum, false, Justify, "start"), new("align", A2uiKind.Enum, false, Align, "stretch")),
            Component("Column", false, new("children", A2uiKind.ChildList, true), new("justify", A2uiKind.Enum, false, Justify, "start"), new("align", A2uiKind.Enum, false, Align, "stretch")),
            Component("List", false, new("children", A2uiKind.ChildList, true), new("direction", A2uiKind.Enum, false, ["vertical", "horizontal"], "vertical"), new("align", A2uiKind.Enum, false, Align, "stretch")),
            Component("Card", false, new A2uiProperty("child", A2uiKind.Child, true)),
            Component("Tabs", false, new A2uiProperty("tabs", A2uiKind.Tabs, true)),
            Component("Modal", false, new("trigger", A2uiKind.Child, true), new("content", A2uiKind.Child, true)),
            Component("Divider", false, new A2uiProperty("axis", A2uiKind.Enum, false, ["horizontal", "vertical"], "horizontal")),
            Component("Button", true, new("child", A2uiKind.Child, true), new("variant", A2uiKind.Enum, false, ["default", "primary", "borderless"], "default"), new("action", A2uiKind.Action, true)),
            Component("TextField", true, new("label", A2uiKind.DynamicString, true), new("value", A2uiKind.DynamicString, true), new("placeholder", A2uiKind.DynamicString),
                new("variant", A2uiKind.Enum, false, ["longText", "number", "shortText", "obscured"], "shortText")),
            Component("CheckBox", true, new("label", A2uiKind.DynamicString, true), new("value", A2uiKind.DynamicBoolean, true)),
            Component("ChoicePicker", true, new("label", A2uiKind.DynamicString), new("variant", A2uiKind.Enum, false, ["multipleSelection", "mutuallyExclusive"], "mutuallyExclusive"),
                new("options", A2uiKind.Options, true), new("value", A2uiKind.DynamicStringList, true), new("displayStyle", A2uiKind.Enum, false, ["checkbox", "chips"], "checkbox"),
                new("filterable", A2uiKind.Boolean, false, null, "false")),
            Component("Slider", true, new("label", A2uiKind.DynamicString), new("min", A2uiKind.Number, false, null, "0"), new("max", A2uiKind.Number, true),
                new("value", A2uiKind.DynamicNumber, true), new("steps", A2uiKind.Integer)),
            Component("DateTimeInput", true, new("value", A2uiKind.DynamicString, true), new("enableDate", A2uiKind.Boolean, false, null, "false"), new("enableTime", A2uiKind.Boolean, false, null, "false"),
                new("min", A2uiKind.DynamicString), new("max", A2uiKind.DynamicString), new("label", A2uiKind.DynamicString))
        }.ToDictionary(component => component.Name, StringComparer.Ordinal),
        new[]
        {
            Function("required", "validationResult", new A2uiProperty("value", A2uiKind.Any, true)),
            Function("regex", "validationResult", new("value", A2uiKind.DynamicString, true), new("pattern", A2uiKind.String, true)),
            Function("length", "validationResult", new("value", A2uiKind.DynamicString, true), new("min", A2uiKind.Integer), new("max", A2uiKind.Integer)),
            Function("numeric", "validationResult", new("value", A2uiKind.DynamicNumber, true), new("min", A2uiKind.Number), new("max", A2uiKind.Number)),
            Function("email", "validationResult", new A2uiProperty("value", A2uiKind.DynamicString, true)),
            Function("formatString", "string", new A2uiProperty("value", A2uiKind.DynamicString, true)),
            Function("formatNumber", "string", new("value", A2uiKind.DynamicNumber, true), new("decimals", A2uiKind.DynamicNumber), new("grouping", A2uiKind.DynamicBoolean)),
            Function("formatCurrency", "string", new("value", A2uiKind.DynamicNumber, true), new("currency", A2uiKind.DynamicString, true), new("decimals", A2uiKind.DynamicNumber), new("grouping", A2uiKind.DynamicBoolean)),
            Function("formatDate", "string", new("value", A2uiKind.DynamicValue, true), new("format", A2uiKind.DynamicString, true)),
            Function("pluralize", "string", new("value", A2uiKind.DynamicNumber, true), new("zero", A2uiKind.DynamicString), new("one", A2uiKind.DynamicString), new("two", A2uiKind.DynamicString),
                new("few", A2uiKind.DynamicString), new("many", A2uiKind.DynamicString), new("other", A2uiKind.DynamicString, true)),
            Function("openUrl", "void", new A2uiProperty("url", A2uiKind.Url, true)) with { RequiresUserActivation = true },
            Function("and", "boolean", new A2uiProperty("values", A2uiKind.BooleanList, true)),
            Function("or", "boolean", new A2uiProperty("values", A2uiKind.BooleanList, true)),
            Function("not", "boolean", new A2uiProperty("value", A2uiKind.DynamicBoolean, true))
        }.ToDictionary(function => function.Name, StringComparer.Ordinal));
}