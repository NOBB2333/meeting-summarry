using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using ArcButton = AwA.Arc.Button;
using ArcButtonVariant = AwA.Arc.ButtonVariant;
using ArcInput = AwA.Arc.Input;
using UiDiv = AwAUI.UI.Div;
using UiImage = AwAUI.UI.Image;
using UiSvg = AwAUI.UI.Svg;
using UiText = AwAUI.UI.Text;

namespace OpenCap.App.Shell;

/// <summary>Compact strongly-typed declarative UI helpers built over AwAUI intrinsics and AwA.Arc primitives.</summary>
public static class ArcUi
{
    public static Node Div(string? @class = null, string? style = null, Action<PointerEvent>? onClick = null, Node[]? children = null)
    {
        var node = new UiDiv();
        if (@class is not null) node.Class = @class;
        if (style is not null) node.Style = style;
        if (onClick is not null) node.OnClick = onClick;
        if (children is not null) node.Children = new NodeList(children);
        return node;
    }

    public static Node Image(ImageSource src, string? @class = null, string? style = null, double? width = null, double? height = null)
    {
        var node = new UiImage { Source = src };
        if (@class is not null) node.Class = @class;
        if (style is not null) node.Style = style;
        if (width is not null) node.Width = (float)width.Value;
        if (height is not null) node.Height = (float)height.Value;
        return node;
    }

    public static Node Svg(SvgDocument doc, double width = 15, double height = 15, string? @class = null)
    {
        var node = new UiSvg(doc) { Width = (float)width, Height = (float)height };
        if (@class is not null) node.Class = @class;
        return node;
    }

    public static Node Icon(SvgDocument doc, int size = 15, string? cls = null)
        => Svg(doc, width: size, height: size, @class: cls ?? "shrink-0");

    public static Node Text(string value, string? cls = null, string? style = null)
    {
        var node = new UiText(value);
        if (cls is not null) node.Class = cls;
        if (style is not null) node.Style = style;
        return node;
    }

    public static Node Row(string cls, params Node[] children)
        => Div(@class: cls, children: children);

    public static Node Row(params Node[] children)
        => Div(@class: "oc-row", children: children);

    public static Node RowWrap(params Node[] children)
        => Div(@class: "oc-row-wrap", children: children);

    public static Node Col(params Node[] children)
        => Div(@class: "oc-col", children: children);

    public static Node Col(string cls, params Node[] children)
        => Div(@class: cls, children: children);

    public static Node CardBox(string? title, Node? rightHeader, params Node[] body)
    {
        if (title is null)
            return Div(@class: "oc-card", children: body);

        var headerChildren = new List<Node> { Text(title, "oc-h2") };
        if (rightHeader is not null) headerChildren.Add(rightHeader);

        return Div(@class: "oc-card-flush", children:
        [
            Div(@class: "oc-card-head", children: headerChildren.ToArray()),
            Div(@class: "oc-col", style: "padding:12px 13px;", children: body)
        ]);
    }

    public static Node SubCard(params Node[] body)
        => Div(@class: "oc-subcard", children: body);

    public static Node Banner(string badgeText, string message, bool isError = false, string? extra = null)
    {
        var textNodes = new List<Node>
        {
            Text(message, style: "font-size:12px;line-height:1.45;")
        };
        if (!string.IsNullOrWhiteSpace(extra))
            textNodes.Add(Text(extra, "oc-caption"));

        return Div(@class: isError ? "oc-banner oc-banner-error" : "oc-banner", children:
        [
            new Badge { Variant = isError ? BadgeVariant.Danger : BadgeVariant.Default, Children = [Text(badgeText)] },
            Div(@class: "oc-col oc-grow", style: "gap:2px;", children: textNodes.ToArray())
        ]);
    }

    public static Node Field(string label, Node control, string? hint = null)
    {
        var nodes = new List<Node> { Text(label, "oc-caption", "font-weight:600;"), control };
        if (!string.IsNullOrWhiteSpace(hint)) nodes.Add(Text(hint, "oc-caption"));
        return Div(@class: "oc-col", style: "gap:4px;", children: nodes.ToArray());
    }

    public static Node Empty(SvgDocument icon, string title, string description, Node? action = null)
    {
        var nodes = new List<Node>
        {
            Div(@class: "oc-icon-box", children: [Icon(icon, 20)]),
            Text(title, "oc-h2"),
            Text(description, "oc-caption", "max-width:360px;text-align:center;")
        };
        if (action is not null) nodes.Add(action);
        return Div(@class: "oc-empty", children: nodes.ToArray());
    }

    public static Node Btn(string label, Action onClick,
        ArcButtonVariant variant = ArcButtonVariant.Secondary,
        ControlSize size = ControlSize.Small,
        bool disabled = false,
        SvgDocument? icon = null,
        bool isLoading = false,
        string? cls = null)
    {
        var content = new List<Node>();
        if (icon is not null) content.Add(Icon(icon, size == ControlSize.Small ? 13 : 15));
        if (!string.IsNullOrEmpty(label)) content.Add(Text(label));
        return new ArcButton
        {
            Variant = variant,
            Size = size,
            Disabled = disabled,
            IsLoading = isLoading,
            Class = cls,
            OnClick = _ => onClick(),
            Children = new NodeList(content)
        };
    }

    public static Node NavButton(string label, SvgDocument icon, bool active, bool collapsed, Action onClick)
    {
        string cls = active
            ? collapsed ? "oc-nav-btn oc-nav-btn-active oc-nav-btn-collapsed" : "oc-nav-btn oc-nav-btn-active"
            : collapsed ? "oc-nav-btn oc-nav-btn-collapsed" : "oc-nav-btn";
        var children = new List<Node> { Icon(icon, 16) };
        if (!collapsed) children.Add(Text(label));
        return new UiDiv
        {
            Class = cls,
            Role = Role.Button,
            AriaLabel = label,
            OnClick = _ => onClick(),
            Children = new NodeList(children)
        };
    }

    public static Node Meter(string label, double percent, string readout, bool green = false)
    {
        double clamped = Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100);
        return Div(@class: "oc-row", style: "gap:8px;", children:
        [
            Text(label, "oc-caption", "min-width:54px;font-weight:600;"),
            Div(@class: "oc-meter-track", children:
            [
                Div(@class: green ? "oc-meter-fill oc-meter-fill-ok" : "oc-meter-fill",
                    style: $"width:{clamped:F1}%;")
            ]),
            Text(readout, "oc-caption oc-mono", "min-width:64px;text-align:right;")
        ]);
    }

    public static Node SelectOf<T>(
        IReadOnlyList<T> items,
        T? selected,
        Func<T, string> label,
        Action<T> onSelect,
        string placeholder = "请选择…",
        bool disabled = false,
        ControlSize size = ControlSize.Small)
    {
        var options = new SelectOption[items.Count];
        string? selectedValue = null;
        for (int i = 0; i < items.Count; i++)
        {
            string val = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            options[i] = new SelectOption(val, label(items[i]));
            if (selected is not null && EqualityComparer<T>.Default.Equals(items[i], selected))
                selectedValue = val;
        }
        return new Select
        {
            Options = options,
            Value = selectedValue,
            Placeholder = placeholder,
            Size = size,
            Disabled = disabled,
            ValueChanged = v =>
            {
                if (int.TryParse(v, out int idx) && idx >= 0 && idx < items.Count)
                    onSelect(items[idx]);
            }
        };
    }

    public static Node CheckboxField(string label, bool isChecked, Action<bool> onChanged, bool disabled = false)
        => new Checkbox
        {
            Label = label,
            Checked = isChecked,
            Disabled = disabled,
            CheckedChanged = onChanged
        };

    public static Node SwitchField(string label, bool isChecked, Action<bool> onChanged, bool disabled = false)
        => new Switch
        {
            Label = label,
            Checked = isChecked,
            Disabled = disabled,
            CheckedChanged = onChanged
        };

    public static Node InputField(string value, Action<string> onChanged, string placeholder = "",
        bool disabled = false, bool readOnly = false, string inputType = "text", ControlSize size = ControlSize.Small,
        string? cls = null, Action? onSubmit = null)
        => new ArcInput
        {
            Value = value,
            Placeholder = placeholder,
            Disabled = disabled,
            ReadOnly = readOnly,
            InputType = inputType,
            Size = size,
            Class = cls,
            ValueChanged = onChanged,
            OnSubmit = onSubmit is null ? null : _ => onSubmit()
        };

    public static Node TextareaField(string value, Action<string> onChanged, string placeholder = "",
        int rows = 4, bool disabled = false, bool readOnly = false, string? cls = null)
        => new Textarea
        {
            Value = value,
            Placeholder = placeholder,
            Rows = rows,
            Disabled = disabled,
            ReadOnly = readOnly,
            Class = cls,
            ValueChanged = onChanged
        };
}
