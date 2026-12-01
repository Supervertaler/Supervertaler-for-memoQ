using System;
using System.Drawing;
using System.Windows.Forms;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// The small window the chat goes into when it is popped out of the editor, to
    /// sit beside the memoQ grid. It holds the same <see cref="ChatPanel"/> (the
    /// conversation, a reply on its way, what was being typed all come along);
    /// closing it puts the panel back into the editor.
    ///
    /// <para>Not owned by the editor on purpose: an owned window is hidden when its
    /// owner is minimised, and the point of popping out is to keep the chat in
    /// view while the editor is out of the way.</para>
    /// </summary>
    internal sealed class ChatPopout : Form
    {
        internal const string WindowTitle = "Supervertaler Chat";

        private readonly Action _putBack;

        /// <param name="putBack">Moves the panel back into the editor. Called when
        /// this window is closed by the user; the editor closing it itself takes the
        /// panel out first.</param>
        public ChatPopout(Action putBack)
        {
            _putBack = putBack;
            Font = Ui.Default;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = WindowTitle;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(520, 760);
            MinimumSize = new Size(380, 360);
            AppIcon.Apply(this);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // While the panel is still in here, closing means "put it back".
            if (Controls.Count > 0) _putBack();
            base.OnFormClosing(e);
        }
    }
}
