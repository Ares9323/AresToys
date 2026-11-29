namespace AresToys.Core.Pipeline;

/// <summary>Well-known string keys used in <see cref="PipelineContext.Bag"/> by baked tasks.</summary>
public static class PipelineBagKeys
{
    /// <summary>Id of the workflow being run, put there by <c>WorkflowRunner</c> before the first step. A step that needs to know
    /// which hotkey started it (hold to dictate) reads it. Type: <c>string</c>.</summary>
    public const string WorkflowId = "workflow_id";

    /// <summary>The <c>NewItem</c> instance to insert via add-to-history. Type: <c>AresToys.Storage.Items.NewItem</c>.</summary>
    public const string NewItem = "new_item";

    /// <summary>Item id assigned after add-to-history. Type: <c>long</c>.</summary>
    public const string ItemId = "item_id";

    /// <summary>Raw payload bytes a task may write to disk. Type: <c>byte[]</c>.</summary>
    public const string PayloadBytes = "payload_bytes";

    /// <summary>File extension to use when save-to-file builds a path (e.g. "png", "txt"). Type: <c>string</c>.</summary>
    public const string FileExtension = "file_extension";

    /// <summary>Absolute path written by save-to-file. Type: <c>string</c>.</summary>
    public const string LocalPath = "local_path";

    /// <summary>Files a workflow must work on instead of looking for its own input. Seeded by
    /// the Explorer resize verbs (<c>--resize</c>) through <c>WorkflowRunner</c>'s initial bag;
    /// <c>arestoys.resize-image-files</c> reads it before the Explorer selection. Type:
    /// <c>string[]</c> of absolute paths.</summary>
    public const string SelectedFiles = "selected_files";

    /// <summary>Id of the uploader that produced the URL currently in <see cref="Text"/>.
    /// Persisted onto the just-inserted history row by <c>UpdateItemUrlTask</c> so the popup
    /// window can attribute "this item was uploaded via X" later. Also serves as the "did an
    /// Upload step actually run" sentinel — UpdateItemUrl only runs when this key is present,
    /// otherwise a non-Upload bag.text (a save path, a decoded QR string) would be mistakenly
    /// committed as the item's URL. Type: <c>string</c>.</summary>
    public const string UploaderId = "uploader_id";

    /// <summary>Title of the window that was snap-captured (when applicable). Type: <c>string</c>.</summary>
    public const string WindowTitle = "window_title";

    /// <summary>Process name (no extension, e.g. <c>firefox</c>) of the app the capture came
    /// from, when it could be resolved. Feeds the <c>%appName</c> file-name token.
    /// Type: <c>string</c>.</summary>
    public const string AppName = "app_name";

    /// <summary>Top-left of the captured region in physical screen pixels — set by the region/
    /// monitor/fullscreen capture tasks so downstream tasks (notably <c>arestoys.pin-to-screen</c>)
    /// can reproduce the exact on-screen origin. Type: <c>(int X, int Y)</c>.</summary>
    public const string CaptureScreenPos = "capture_screen_pos";

    /// <summary>Set by <c>arestoys.capture-region</c> only when the user committed MORE THAN ONE
    /// rect in the overlay (multi-region mode, autoConfirmOnFirstSelection=false). Each entry is
    /// one cropped PNG plus the physical-pixel top-left where it came from. <see cref="PayloadBytes"/>
    /// still carries the bbox-sized composite for back-compat with Save / History / Upload;
    /// downstream tasks that want per-rect behaviour (notably <c>arestoys.pin-to-screen</c>) read
    /// this list instead so the user gets N separate pins / files rather than one composite with a
    /// transparent halo. Type: <c>IReadOnlyList&lt;(int X, int Y, byte[] Png)&gt;</c>.</summary>
    public const string MultiRegionParts = "multi_region_parts";

    /// <summary>Fan-out request: a step that produced several independent results (capture region
    /// with "export each region separately") puts one complete bag per result here. The executor
    /// removes the key after that step and runs the remaining steps once per bag, resetting the
    /// bag to each entry in turn, so Save / History / Upload see one image per pass.
    /// Type: <c>IReadOnlyList&lt;IReadOnlyDictionary&lt;string, object&gt;&gt;</c>.</summary>
    public const string SplitParts = "split_parts";

    /// <summary>Set by the executor during a fan-out pass: the shared list where notifications are
    /// collected instead of shown, so the user gets one summary toast after the last part rather
    /// than one per part. <see cref="IPipelineNotifier"/> implementations append a snapshot of the
    /// bag here when the key is present. Type: <c>List&lt;IReadOnlyDictionary&lt;string, object&gt;&gt;</c>.</summary>
    public const string SplitNotices = "split_notices";

    /// <summary>Set by a step during a fan-out pass to drop the current part only (the editor
    /// cancelled on one region): the executor skips the part's remaining steps and moves on to the
    /// next part, where <see cref="PipelineContext.Abort"/> would stop every part. Type: <c>bool</c>.</summary>
    public const string SkipSplitPart = "skip_split_part";

    /// <summary>Colour produced by the color-sampler / color-picker steps. Downstream
    /// <c>arestoys.copy-color-*</c> tasks read this and emit the colour in their respective format
    /// to the clipboard, letting users compose "pick → format" pipelines without per-format
    /// hardcoding inside the sampler. Type: <c>AresToys.Editor.Model.ShapeColor</c>.</summary>
    public const string Color = "color";

    /// <summary>Set to <c>true</c> by <c>OpenEditorBeforeUploadTask</c> when the user saved a
    /// genuinely-different version of the bytes (post-edit payload differs from pre-edit).
    /// Downstream tasks with a <c>skipIfNotModified</c> toggle read this to know whether to
    /// run — lets workflows build "save before/after only when actually edited" flows.</summary>
    public const string PayloadModified = "payload_modified";

    /// <summary>The pipeline's "current text" — overwritten by every step that produces a
    /// textual artifact (SaveToFile / SaveSvg / SaveAs / RecordScreen → the saved path; Upload /
    /// Shorten URL → the uploaded URL; QrRead → the decoded text; ConvertColor → the formatted
    /// colour). Read as a zero-config default by AddText, AddFile, the QR converters, OpenUrl,
    /// UpdateItemUrl and the ToastBuilder. Workflows are linear, so "last writer wins" matches
    /// the user's mental model — Add text after Upload gets the URL, Add text after Scan QR
    /// gets the decoded text, etc. Consolidates the legacy <c>upload_url</c> / <c>upload_urls</c>
    /// keys (removed 0.1.17): Upload writes its URL straight into <see cref="Text"/>.</summary>
    public const string Text = "text";
}
