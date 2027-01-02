<%@ Page Title="Around content" Language="C#" MasterPageFile="~/Site.Master" AutoEventWireup="true" CodeBehind="Surround.aspx.cs" Inherits="Sample.WebForms.SurroundPage" %>

<asp:Content ContentPlaceHolderID="Main" runat="server">
    <asp:ScriptManager runat="server" />

    <h1>Around content</h1>
    <p>
        A prop can be content of the page: markup and controls. The component says where it goes, and Web Forms renders it
        there; a React component has it as an element, and <code>children</code> as any other. It stays the page's, so it posts back, validates and updates as it would anywhere, and the
        component keeps its own state around it until a full postback loads the page anew.
    </p>
    <ul>
        <li><a href="/Surround.aspx">rendered</a> on the server, and hydrated.</li>
        <li><a href="?render=off">render=off</a>: in the browser alone, where the component appears around the content.</li>
        <li><a href="?mode=server">mode=server</a>: it throws on the server. The content is sent without it, the page hears
            of it, and the browser renders it.</li>
        <li><a href="?mode=browser">mode=browser</a>: it throws in the browser, once it is counted. The content stays.</li>
        <li><a href="?mode=omit">mode=omit</a>: it does not place its content, which is shown after it all the
            same. The components in the content have no place in its tree, and stay as the server rendered them.</li>
        <li><a href="/Framed.aspx">A master page</a> whose whole form is a component's content.</li>
    </ul>
    <p class="log"><asp:Literal ID="Failure" runat="server" Mode="Encode" /></p>

    <node:Component ID="Outer" runat="server" Name="Frame" OnCommand="Frame_Command" OnServerRenderFailed="Outer_ServerRenderFailed">
        <node:ComponentProp Name="title" Value="Around the form" />
        <node:ComponentCallback Name="onReport" CommandName="Report" />
        <node:ComponentProp Name="toolbar">
            <p>
                <asp:TextBox ID="Find" runat="server" />
                <asp:Button ID="Search" runat="server" Text="Search" CausesValidation="false" OnClick="Search_Click" />
                <asp:Literal ID="Found" runat="server" Mode="Encode" />
            </p>
            <node:Component ID="InToolbar" runat="server" Name="FrameNote" />
        </node:ComponentProp>

        <node:ComponentProp Name="children">
            <p>
                <asp:Label runat="server" AssociatedControlID="Who" Text="Your name" />
                <asp:TextBox ID="Who" runat="server" />
                <asp:RequiredFieldValidator ID="WhoRequired" runat="server" ControlToValidate="Who" ErrorMessage="A name is needed." ForeColor="#aa1111" Display="Dynamic" />
                <asp:Button ID="Save" runat="server" Text="Full postback" OnClick="Save_Click" />
            </p>
            <p class="log">The page rendered at <%= DateTime.Now.ToString("T") %>. <asp:Literal ID="Saved" runat="server" Mode="Encode" /></p>

            <node:Component ID="Note" runat="server" Name="FrameNote" />

            <asp:UpdatePanel ID="Panel" runat="server">
                <ContentTemplate>
                    <p class="log">
                        The panel rendered at <asp:Literal ID="PanelTime" runat="server" />, after <asp:Literal ID="PostbackCount" runat="server" /> postbacks.
                        <asp:Button ID="Refresh" runat="server" Text="Partial postback" CausesValidation="false" OnClick="Refresh_Click" />
                    </p>
                    <node:Component ID="InPanel" runat="server" Name="FrameNote" />

                    <%-- The panel renders this one again, and its content with it: it keeps its count, around the new content. --%>
                    <node:Component ID="Inner" runat="server" Name="Frame" OnCommand="Frame_Command">
                        <node:ComponentProp Name="title" Value="Inside the panel" />
                        <node:ComponentCallback Name="onReport" CommandName="Report" />

                        <node:ComponentProp Name="children">
                            <p>
                                <asp:TextBox ID="Remark" runat="server" />
                                <asp:Button ID="Add" runat="server" Text="Add a remark" CausesValidation="false" OnClick="Add_Click" />
                                <asp:Literal ID="Remarks" runat="server" Mode="Encode" />
                            </p>
                            <node:Component ID="InInner" runat="server" Name="FrameNote" />
                        </node:ComponentProp>
                    </node:Component>
                </ContentTemplate>
            </asp:UpdatePanel>
        </node:ComponentProp>
    </node:Component>
</asp:Content>
