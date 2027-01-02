using System;
using System.Web.UI;

using Alethic.Node.AspNet.Components;

namespace Sample.WebForms;

/// <summary>
/// Components that surround the page's own controls.
/// </summary>
public partial class SurroundPage : Page
{

    /// <summary>
    /// How many postbacks the page has seen, kept in view state.
    /// </summary>
    int Postbacks
    {
        get => ViewState[nameof(Postbacks)] as int? ?? 0;
        set => ViewState[nameof(Postbacks)] = value;
    }

    /// <summary>
    /// Makes the outer component fail, or render in the browser alone, as the query string asks.
    /// </summary>
    /// <param name="sender">The page.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Page_Load(object sender, EventArgs e)
    {
        Outer.Props["mode"] = Request.QueryString["mode"] ?? "";
        Outer.ServerRender = Request.QueryString["render"] != "off";

        if (IsPostBack)
            Postbacks++;
    }

    /// <summary>
    /// Greets whoever the form names, where it is valid.
    /// </summary>
    /// <param name="sender">The button.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Save_Click(object sender, EventArgs e)
    {
        if (IsValid)
            Saved.Text = $"Hello, {Who.Text}.";
    }

    /// <summary>
    /// Answers the field in the component's toolbar.
    /// </summary>
    /// <param name="sender">The button.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Search_Click(object sender, EventArgs e)
    {
        Found.Text = $"Searched for {Find.Text}.";
    }

    /// <summary>
    /// Updates the panel, which the button being in it does.
    /// </summary>
    /// <param name="sender">The button.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Refresh_Click(object sender, EventArgs e)
    {

    }

    /// <summary>
    /// Adds a remark to those view state keeps.
    /// </summary>
    /// <param name="sender">The button.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Add_Click(object sender, EventArgs e)
    {
        Remarks.Text += $" {Remark.Text}.";
        Remark.Text = "";
    }

    /// <summary>
    /// Answers either frame.
    /// </summary>
    /// <param name="sender">The control.</param>
    /// <param name="e">The command.</param>
    protected void Frame_Command(object sender, ComponentCommandEventArgs e)
    {
        e.Result = $"The page heard {e.Argument<int>(0)} at {DateTime.Now:T}.";
    }

    /// <summary>
    /// Shows why the outer component did not render on the server, where a site would log it.
    /// </summary>
    /// <param name="sender">The control.</param>
    /// <param name="e">Why.</param>
    protected void Outer_ServerRenderFailed(object sender, ComponentRenderFailedEventArgs e)
    {
        Failure.Text = e.Exception.Message.Split('\n')[0];
    }

    /// <summary>
    /// Gives the panel its time and count.
    /// </summary>
    /// <param name="sender">The page.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Page_PreRender(object sender, EventArgs e)
    {
        PanelTime.Text = DateTime.Now.ToString("T");
        PostbackCount.Text = Postbacks.ToString();
    }

}
