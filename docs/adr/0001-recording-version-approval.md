# Require approval when recorder completion is uncertain

Internet Radio Recorder opens the final filename during a capture, and its sidecar appears near the start. Checking for a writer and waiting for changes to stop protects active files but cannot prove that the recorder will never reopen an idle file.

The archive uses the writer check and quiet interval to decide when to offer a candidate for local review. With no verified completion signal, publication requires the owner to approve the exact file version. A change to the file invalidates its approval. This retains unattended discovery while giving the owner control over what becomes publicly playable.
