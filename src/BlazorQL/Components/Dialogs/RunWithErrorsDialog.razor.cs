namespace BlazorQL;

/// <summary>
/// Asked before a run when the validator finds errors in what it would send. A question rather
/// than a refusal: the validator is a stand-in for the server's, and the schema it checks against
/// can be older than the server's, so the user keeps the last word.
/// </summary>
public partial class RunWithErrorsDialog
{
    [Parameter]
    [EditorRequired]
    public IReadOnlyList<OperationDiagnostic> Errors { get; set; } = [];

    [Parameter]
    public EventCallback OnRun { get; set; }

    [Parameter]
    public EventCallback OnClose { get; set; }
}
