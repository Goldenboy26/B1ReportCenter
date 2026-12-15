namespace Reports
{
    // Print history and the reprint authorization belong to B1: they run inside B1's own report opener, which ReportExecutionService
    // activates. The SDK exposes no hook into it, so this add-on neither reads nor writes any of it and has no reprint password of its own.
    internal sealed class ReprintWorkflowService
    {
        public const string Note = "Printing and reprint authorization are handled by B1.";
    }
}
