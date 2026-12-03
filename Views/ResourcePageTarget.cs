namespace LinxLauncher.Views;

public sealed record ResourcePageTarget(string Route, Guid? InstanceId = null, Guid? WorldId = null,
    Guid? DraftId = null, string? LocalFile = null, Guid? TaskId = null, string? Action = null);
