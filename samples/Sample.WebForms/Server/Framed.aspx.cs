using System;
using System.Web.UI;

namespace Sample.WebForms;

/// <summary>
/// A page in a master page whose form is a component's content.
/// </summary>
public partial class FramedPage : Page
{

    /// <summary>
    /// Adds the word to those view state keeps.
    /// </summary>
    /// <param name="sender">The button.</param>
    /// <param name="e">The event's arguments.</param>
    protected void Send_Click(object sender, EventArgs e)
    {
        if (IsValid)
            Sent.Text += $" {Word.Text}.";
    }

}
