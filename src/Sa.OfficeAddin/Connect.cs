using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Cloakwing.OfficeAddIn
{
    /// <summary>
    /// The add-in Word and Excel load. Adds a "Mask document" button to the Home tab that shows the
    /// review sidebar for the active window.
    /// </summary>
    [ComVisible(true)]
    [Guid("7B0E6C52-3C1A-4F6B-9E2D-5A1C8D4F2B10")]
    [ProgId("Cloakwing.OfficeAddIn")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class Connect : IDTExtensibility2, IRibbonExtensibility, ICustomTaskPaneConsumer
    {
        private const string RibbonXml =
            "<customUI xmlns=\"http://schemas.microsoft.com/office/2009/07/customui\">" +
            "<ribbon><tabs><tab idMso=\"TabHome\">" +
            "<group id=\"CloakwingGroup\" label=\"Cloakwing\">" +
            "<button id=\"CloakwingToggle\" label=\"Mask document\" size=\"large\" imageMso=\"Lock\" " +
            "screentip=\"Cloakwing\" " +
            "supertip=\"Review and mask sensitive information in this document. Everything runs on this computer.\" " +
            "onAction=\"TogglePane\" />" +
            "</group></tab></tabs></ribbon></customUI>";

        private object _app;
        private ICTPFactory _factory;
        private readonly Dictionary<int, object> _panes = new Dictionary<int, object>(); // window handle to task pane

        public void OnConnection(object application, int connectMode, object addInInst, ref Array custom) { _app = application; }
        public void OnDisconnection(int removeMode, ref Array custom) { _panes.Clear(); _factory = null; _app = null; }
        public void OnAddInsUpdate(ref Array custom) { }
        public void OnStartupComplete(ref Array custom) { }
        public void OnBeginShutdown(ref Array custom)
        {
            // Never leave review highlights behind in a document.
            foreach (var pane in _panes.Values)
            {
                try { dynamic p = pane; var content = p.ContentControl as ReviewPane; if (content != null) content.ClearHighlights(); }
                catch (COMException) { }
            }
        }

        public void CTPFactoryAvailable(ICTPFactory factory) { _factory = factory; }

        public string GetCustomUI(string ribbonId) { return RibbonXml; }

        /// <summary>Ribbon callback: show or hide the sidebar for the active window.</summary>
        public void TogglePane(object control)
        {
            try
            {
                dynamic app = _app;
                if (_factory == null || app == null) return;
                dynamic window = app.ActiveWindow;
                if (window == null) { MessageBox.Show("Open a document first.", "Cloakwing"); return; }

                int key = 0;
                try { key = (int)window.Hwnd; }
                catch (Exception) { /* older Office: one pane for the whole application */ }

                object existing;
                if (_panes.TryGetValue(key, out existing))
                {
                    try
                    {
                        dynamic p = existing;
                        bool show = !(bool)p.Visible;
                        var shown = p.ContentControl as ReviewPane;
                        if (shown != null) { if (show) shown.ShowHighlights(); else shown.ClearHighlights(); }
                        p.Visible = show;
                        return;
                    }
                    catch (COMException) { _panes.Remove(key); } // that window was closed; make a new pane
                }

                dynamic pane = _factory.CreateCTP(ReviewPane.ComProgId, "Cloakwing", window);
                pane.Width = ReviewPane.Px(380);
                var content = pane.ContentControl as ReviewPane;
                if (content != null) content.Attach(_app);
                pane.Visible = true;
                _panes[key] = pane;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Cloakwing could not open its sidebar:\n\n" + ex.Message, "Cloakwing",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
