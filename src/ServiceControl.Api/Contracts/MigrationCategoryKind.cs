namespace ServiceControl.Api.Contracts;

/// <summary>
/// When a category is copied: required categories with ServiceControl stopped, optional ones in the background once
/// it has opened.
/// </summary>
public enum MigrationCategoryKind
{
    Required,
    Optional
}
