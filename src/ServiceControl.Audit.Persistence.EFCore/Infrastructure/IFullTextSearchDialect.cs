namespace ServiceControl.Audit.Persistence.EFCore.Infrastructure;

using ServiceControl.Audit.Persistence.EFCore.Entities;

interface IFullTextSearchDialect
{
    // Pages a TimeSent-sorted search by key and reads the page's rows afterwards.
    bool PagesSearchByKey { get; }

    IQueryable<AuditMessageEntity> Search(IQueryable<AuditMessageEntity> source, string searchTerms);
}
