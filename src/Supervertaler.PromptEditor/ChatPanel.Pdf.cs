using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;
using Supervertaler.Core;
using Supervertaler.Core.Models;
using Supervertaler.MemoQ.Settings;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// A PDF waiting under the box: "Send as PDF" (the default: the AI sees the
    /// pages, layout, drawings and scans) or "Send as text only" (cheaper; only the
    /// text PdfPig finds). A model that cannot read PDFs gets the text; a PDF with
    /// no text (a scan) can only go as a PDF. Before big attachments go out, the
    /// chat says roughly what they cost (27 Nov 2026).
    /// </summary>
    internal sealed partial class ChatPanel
    {
        /// <summary>The waiting PDFs' text and choice, by attachment.</summary>
        private readonly Dictionary<DocumentAttachment, PdfChoice> _pdf = new Dictionary<DocumentAttachment, PdfChoice>();

        internal sealed class PdfChoice
        {
            /// <summary>The PDF's text; null when the reader could not run or found none.</summary>
            public string Text;
            public int Pages;
            /// <summary>What to tell the translator about the text (scanned, password), or null.</summary>
            public string Remark;
            /// <summary>The translator chose "Send as text only".</summary>
            public bool AsText;

            public bool HasText => !string.IsNullOrEmpty(Text);

            /// <summary>Reads the text off the window's thread. Never throws.</summary>
            internal static PdfChoice Read(byte[] pdf)
            {
                try { return ReadWithPdfPig(pdf); }
                catch (Exception ex) when (ex is FileNotFoundException || ex is FileLoadException || ex is TypeLoadException || ex is BadImageFormatException)
                {
                    // The Supervertaler-PdfPig folder is missing or damaged: the PDF still goes as a PDF.
                    return new PdfChoice { Remark = "The PDF text reader is missing (" + MemoQAssemblies.PdfPigFolder + " folder), so this PDF can only be sent as a PDF." };
                }
            }

            // Kept apart so that a missing PdfPig fails here, where Read catches it,
            // and not when the caller is compiled.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private static PdfChoice ReadWithPdfPig(byte[] pdf)
            {
                var r = ChatPdfText.Read(pdf);
                return new PdfChoice { Text = r.HasText ? r.Text : null, Pages = r.Pages, Remark = ChatPdfText.Remark(r) };
            }
        }

        private string CoreProvider => LlmProviders.CoreKey(CurrentProvider);

        /// <summary>This PDF goes as its text: chosen, or the model cannot read PDFs.</summary>
        private bool SendsAsText(PdfChoice c) => c.HasText && (c.AsText || !ProviderReadsPdf(CurrentProvider));

        /// <summary>Why the waiting attachments cannot go to this model, or null.</summary>
        private string UnsendablePdfProblem()
        {
            if (ProviderReadsPdf(CurrentProvider)) return null;
            foreach (var d in _pendingDocs)
                if (_pdf.TryGetValue(d, out var c) && !c.HasText)
                    return d.FileName + " cannot go to " + CurrentProvider + ": this model cannot read PDFs, and the PDF has no text to send instead"
                         + " (a scan, or protected). Choose Anthropic, OpenAI or Google above, or remove it.";
            return null;
        }

        /// <summary>The waiting documents as they are saved and sent: a PDF sent as text becomes its text.</summary>
        private List<DocumentAttachment> PreparedDocuments()
        {
            var list = new List<DocumentAttachment>(_pendingDocs.Count);
            foreach (var d in _pendingDocs)
            {
                if (_pdf.TryGetValue(d, out var c) && SendsAsText(c))
                    list.Add(new DocumentAttachment { FileName = d.FileName, ExtractedText = c.Text, FileSize = d.FileSize, Pages = d.Pages });
                else
                    list.Add(d);
            }
            return list;
        }

        /// <summary>Estimated tokens for one waiting document, as it would go now.</summary>
        private int EstimatedTokens(DocumentAttachment d)
        {
            if (_pdf.TryGetValue(d, out var c))
                return SendsAsText(c) ? ChatAttachmentCost.TextTokens(c.Text) : ChatAttachmentCost.PdfTokens(CoreProvider, CurrentModel, d.Pages, d.FileSize);
            return ChatAttachmentCost.TextTokens(d.ExtractedText);
        }

        /// <summary>
        /// What big attachments will cost, or null when they are small. Shown once;
        /// the second click on Send sends.
        /// </summary>
        private string AttachmentSizeWarning()
        {
            var tokens = _pendingDocs.Sum(EstimatedTokens);
            if (tokens <= ChatAttachmentCost.AskAboveTokens) return null;
            return "The attachments come to " + ChatAttachmentCost.Describe(CoreProvider, CurrentModel, tokens) + " with " + CurrentModel
                 + ", sent with this question and the next " + (ChatAttachmentCost.QuestionsPerDocument - 1) + ".";
        }

        /// <summary>The tooltip on a PDF's name: both ways of sending it, with what each costs.</summary>
        private string PdfTip(DocumentAttachment d, PdfChoice c)
        {
            var lines = new List<string>();
            lines.Add(ProviderReadsPdf(CurrentProvider)
                ? "As PDF: " + ChatAttachmentCost.Describe(CoreProvider, CurrentModel, ChatAttachmentCost.PdfTokens(CoreProvider, CurrentModel, d.Pages, d.FileSize))
                : "As PDF: " + CurrentProvider + " models cannot read PDFs");
            if (c.HasText) lines.Add("As text only: " + ChatAttachmentCost.Describe(CoreProvider, CurrentModel, ChatAttachmentCost.TextTokens(c.Text)));
            if (c.Remark != null) lines.Add(c.Remark);
            return string.Join("\n", lines);
        }

        /// <summary>"as PDF ▾" / "as text only ▾" on the chip; a click opens the choice.</summary>
        private LinkLabel PdfModeLink(DocumentAttachment d, PdfChoice c)
        {
            var readsPdf = ProviderReadsPdf(CurrentProvider);
            var text = !c.HasText ? (readsPdf ? "as PDF (no text)" : "cannot be sent")
                     : SendsAsText(c) ? "as text only ▾" : "as PDF ▾";
            var link = new LinkLabel
            {
                Name = "pdfMode",
                Text = text,
                AutoSize = true,
                Location = new Point(Dpi.Scale(4), Dpi.Scale(52)),
                LinkColor = !c.HasText && !readsPdf ? Color.Firebrick : SystemColors.HotTrack,
            };
            _tips.SetToolTip(link, PdfTip(d, c));
            link.LinkClicked += (s, e) =>
            {
                var menu = new ContextMenuStrip();
                var asPdf = new ToolStripMenuItem("Send as PDF  (pages, layout, drawings and scans)")
                {
                    Checked = !SendsAsText(c),
                    Enabled = readsPdf,
                    ToolTipText = readsPdf ? null : CurrentProvider + " models cannot read PDFs",
                };
                var asText = new ToolStripMenuItem("Send as text only  (cheaper; the text alone)")
                {
                    Checked = SendsAsText(c),
                    Enabled = c.HasText,
                    ToolTipText = c.HasText ? null : c.Remark,
                };
                asPdf.Click += (s2, e2) => SetPdfMode(c, false);
                asText.Click += (s2, e2) => SetPdfMode(c, true);
                menu.Items.Add(asPdf);
                menu.Items.Add(asText);
                if (c.Remark != null) menu.Items.Add(new ToolStripMenuItem(c.Remark) { Enabled = false });
                menu.Closed += (s2, e2) => BeginInvoke((Action)menu.Dispose);
                menu.Show(link, new Point(0, link.Height));
            };
            return link;
        }

        private void SetPdfMode(PdfChoice c, bool asText)
        {
            c.AsText = asText;
            _sizeWarned = false;
            RefreshStrip();
            var warning = AttachmentSizeWarning();
            Status(warning ?? PendingLine());
        }
    }
}
