using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web.UI;

namespace Alethic.Node.AspNet.Components;

/// <summary>
/// Content of the page in a <see cref="Component"/>'s props: markup and controls nested in a <see
/// cref="ComponentProp"/>, or directly in the control, which Web Forms renders where the component places them.
/// </summary>
/// <remarks>
/// The component is never given the content's HTML. On the server the module is given an object with <c>html</c>, which
/// stands for the content, and in the browser one with the <c>element</c> the content is in. Either is marked with a
/// symbol, <c>Symbol.for("alethic.node.content")</c>, which nothing read from JSON can have, so data is never mistaken
/// for content.
///
/// Made only from markup. Code may move it to another key, or take it away, and then it is not rendered.
/// </remarks>
public sealed class ComponentContent : ComponentValue
{

    /// <summary>
    /// The key of the object content is kept as in view state, and sent to the script as.
    /// </summary>
    internal const string StateKey = "$componentContent";

    /// <summary>
    /// Whether a control's markup has code blocks, which are rendered by a method the page compiles rather than by
    /// controls. Only <see cref="Control"/> itself can tell.
    /// </summary>
    static readonly Func<Control, bool> HasCodeBlocks = (Func<Control, bool>)Delegate.CreateDelegate(
        typeof(Func<Control, bool>),
        typeof(Control).GetMethod("HasRenderDelegate", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(Control).FullName, "HasRenderDelegate"));

    /// <summary>
    /// What a literal holds that is not content: whitespace and comments.
    /// </summary>
    static readonly Regex Blank = new(@"^(\s|<!--.*?-->)*$", RegexOptions.Singleline);

    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="key">Where the markup declares it: its prop's path.</param>
    /// <param name="container">The control it is in.</param>
    internal ComponentContent(string key, Control container)
    {
        Key = key;
        Container = container;
    }

    /// <summary>
    /// Where the markup declares it: its prop's path in the props.
    /// </summary>
    internal string Key { get; }

    /// <summary>
    /// The control it is in.
    /// </summary>
    internal Control Container { get; }

    /// <summary>
    /// Whether a control has content: anything in it but props, whitespace and comments.
    /// </summary>
    /// <param name="container">The control.</param>
    internal static bool IsIn(Control container)
    {
        return HasCodeBlocks(container) || container.Controls.Cast<Control>().Any(i => i switch
        {
            ComponentProp or ComponentCallback => false,
            LiteralControl literal => Blank.IsMatch(literal.Text ?? "") == false,
            _ => true,
        });
    }

    /// <summary>
    /// The key in content's view-state object.
    /// </summary>
    /// <param name="element">An object.</param>
    /// <returns>The key; <see langword="null"/> where it is not content's.</returns>
    internal static string? ReadKey(JsonElement element)
    {
        var properties = element.EnumerateObject().Take(2).ToList();
        return properties.Count == 1 && properties[0].Name == StateKey && properties[0].Value.ValueKind == JsonValueKind.String
            ? properties[0].Value.GetString()
            : null;
    }

    /// <inheritdoc />
    internal override void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString(StateKey, Key);
        writer.WriteEndObject();
    }

}
