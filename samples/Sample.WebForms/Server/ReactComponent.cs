using System.Web.UI;

using Alethic.Node.AspNet.Components;

namespace Sample.WebForms;

/// <summary>
/// A <see cref="Component"/> for a site whose components are React's: what is between its tags is the component's
/// <c>children</c>, as it is in JSX.
/// </summary>
/// <remarks>
/// <see cref="Component"/> knows no framework, and so has content only in a prop the page names. This names it, by moving
/// what the page's parser finds in the control, other than its props, into a prop of that name. A code block cannot be
/// moved, since it is not a control: it goes in a <see cref="ComponentProp"/>.
/// </remarks>
public class ReactComponent : Component
{

    /// <summary>
    /// The prop that what is between the tags goes in, once there is any.
    /// </summary>
    ComponentProp? _children;

    /// <summary>
    /// Adds what the parser found in the control.
    /// </summary>
    /// <param name="obj">A prop, or a part of the children.</param>
    protected override void AddParsedSubObject(object obj)
    {
        if (obj is ComponentProp or ComponentCallback)
        {
            base.AddParsedSubObject(obj);
            return;
        }

        if (_children is null)
            Controls.Add(_children = new ComponentProp() { Name = "children" });

        _children.Controls.Add((Control)obj);
    }

}
