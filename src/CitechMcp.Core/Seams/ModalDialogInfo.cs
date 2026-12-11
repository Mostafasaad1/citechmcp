namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A blocking modal dialog currently shown by Graphics Builder,
    /// detected by the modal-dialog watchdog. Non-null from
    /// <see cref="IGraphicsBuilderBridge.DetectModalDialog"/> means the
    /// current COM operation must fail fast with
    /// <c>builder_modal_dialog</c> and this dialog text.
    /// </summary>
    public sealed class ModalDialogInfo
    {
        public string Title { get; set; }

        public string Text { get; set; }
    }
}
