namespace Sample.WebForms;

public partial class FramedPage
{

    /// <summary>
    /// The field.
    /// </summary>
    protected global::System.Web.UI.WebControls.TextBox Word = null!;

    /// <summary>
    /// Its validator.
    /// </summary>
    protected global::System.Web.UI.WebControls.RequiredFieldValidator WordRequired = null!;

    /// <summary>
    /// The button that posts it.
    /// </summary>
    protected global::System.Web.UI.WebControls.Button Send = null!;

    /// <summary>
    /// The words so far.
    /// </summary>
    protected global::System.Web.UI.WebControls.Literal Sent = null!;

    /// <summary>
    /// The component in the master page's.
    /// </summary>
    protected global::Alethic.Node.AspNet.Components.Component Note = null!;

}
