namespace StatusLine.Blocks.BuiltIns.Project;

/// <summary>Catalog metadata for GitDetailed; evaluation is redirected to the shared Git collector.</summary>
internal sealed class GitDetailedBlock() : GitBlock(StatusLineBlockKind.GitDetailed);
