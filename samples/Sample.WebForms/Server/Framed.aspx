<%@ Page Title="In a component" Language="C#" MasterPageFile="~/Framed.Master" AutoEventWireup="true" CodeBehind="Framed.aspx.cs" Inherits="Sample.WebForms.FramedPage" %>

<asp:Content ContentPlaceHolderID="Main" runat="server">
    <h1>In a component</h1>
    <p>
        The master page's component surrounds this page, which needs to know nothing of it. There is no
        <code>ScriptManager</code> here, so every postback is a full one. <a href="/Surround.aspx">Back</a>.
    </p>
    <p>
        <asp:TextBox ID="Word" runat="server" />
        <asp:RequiredFieldValidator ID="WordRequired" runat="server" ControlToValidate="Word" ErrorMessage="A word is needed." ForeColor="#aa1111" Display="Dynamic" />
        <asp:Button ID="Send" runat="server" Text="Send" OnClick="Send_Click" />
    </p>
    <p class="log"><asp:Literal ID="Sent" runat="server" Mode="Encode" /></p>
    <node:Component ID="Note" runat="server" Name="FrameNote" />
</asp:Content>
