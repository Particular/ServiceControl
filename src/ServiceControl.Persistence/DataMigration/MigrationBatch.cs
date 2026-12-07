namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Generic;

/// <summary>
/// When a category is copied. Required categories are copied with ServiceControl closed, because the host must
/// not serve a half copied instance. Optional ones are copied in the background once it is open.
/// </summary>
public enum MigrationCategoryKind { Required, Optional }

/// <summary>
/// One kind of data, such as endpoint settings, copied as a unit and resumed from its own cursor. It waits as
/// <see cref="MigrationCategoryState.Blocked" /> while its MustFollow category is unfinished. With MustFollowIsDataLink its rows
/// need that category's rows, so abandoning that category abandons this one too. An optional category with HasWindow
/// copies only the rows dated at or after the date its row holds, and is walked newest first with a <see cref="MigrationDateCursor" />.
/// </summary>
public sealed record MigrationCategory(
    string Id,
    MigrationCategoryKind Kind,
    bool CarriesBodies,
    int Order,
    string? MustFollow = null,
    bool MustFollowIsDataLink = false,
    bool HasWindow = false);

/// <summary>A message body read from the source, as bytes plus its content type.</summary>
public sealed record MigrationBody(ReadOnlyMemory<byte> Content, string ContentType);

/// <summary>One item read from the source.</summary>
/// <param name="SourceId">The row's identifier in the old database. It is what the engine logs when the row is skipped, and what <see cref="IMigrationSource.ReadBody" /> takes.</param>
/// <param name="Document">The row itself, as the object the source read. The target's writer for that category is what knows the type.</param>
/// <param name="Metadata">Facts about the row that the document does not carry. Empty when the source has none to add.</param>
/// <param name="Body">The message body, or null when the source did not attach one and the engine has not fetched it.</param>
public sealed record MigrationRow(
    string SourceId,
    object Document,
    IReadOnlyDictionary<string, object?> Metadata,
    MigrationBody? Body = null);

/// <summary>Rows read from the source together, plus the cursor to resume after them.</summary>
/// <param name="Rows">The rows, which can be empty when every document in this stretch turned into no row. The cursor past them still has to be saved.</param>
/// <param name="Cursor">Where the source got to. A later read handed this back carries on after it.</param>
public sealed record MigrationBatch(IReadOnlyList<MigrationRow> Rows, string Cursor);
