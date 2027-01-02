namespace Parley.Core.Claude
{
    public sealed record ClaudeAttachmentProcessRequest(
        ProcessRequest Process, SessionContext Session, ClaudeAttachmentDirectory AttachmentDirectory);
}
