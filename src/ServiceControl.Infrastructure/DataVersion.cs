#nullable enable
namespace ServiceControl.Infrastructure
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.CodeAnalysis;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;

    /// <summary>
    /// An opaque version of a query result, sent to clients as an HTTP entity-tag.
    /// </summary>
    [DebuggerDisplay("{validator ?? \"None\",nq}")]
    public readonly struct DataVersion : IEquatable<DataVersion>
    {
        readonly string? validator;

        DataVersion(string validator) => this.validator = validator;

        public static readonly DataVersion None = default;

        static readonly byte[] Separator = "|"u8.ToArray();
        static readonly byte[] Colon = ":"u8.ToArray();

        [MemberNotNullWhen(true, nameof(validator))]
        public bool HasValue => validator is not null;

        /// <summary>A version the backend made itself.</summary>
        public static DataVersion FromToken(string token) =>
            string.IsNullOrEmpty(token) ? None : new DataVersion(token);

        public static DataVersion FromToken(long token) =>
            new(token.ToString(CultureInfo.InvariantCulture));

        /// <summary>
        /// A version over the query behind the page. Every field the response shows has to be covered by a
        /// term.
        /// </summary>
        public static DataVersion Compose(params (string Name, object? Value)[]? terms) =>
            terms is null || terms.Length == 0
                ? None
                : new DataVersion(Digest(terms).ToString());

        /// <summary>
        /// A version over a list the response renders row by row. <paramref name="summary"/> covers whatever
        /// the response says about the list as a whole, such as the total behind Total-Count when the rows are
        /// only one page of it, and one term per row covers the rows themselves. Every field a row shows has
        /// to appear in <paramref name="fields"/>, and each is length prefixed, so no value can pose as a
        /// different set of fields. Rows are named by position, so a caller whose query has no ORDER BY has to
        /// sort them first.
        /// </summary>
        public static DataVersion OverRows<TRow>((string Name, object? Value)[]? summary, IEnumerable<TRow> rows, Func<TRow, object?[]> fields)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(fields);

            var terms = new List<(string Name, object? Value)>(summary ?? []);
            var row = 0;

            foreach (var item in rows)
            {
                terms.Add((FormattableString.Invariant($"row{row++}"), Row(fields(item))));
            }

            return Compose([.. terms]);
        }

        public bool Equals(DataVersion other) =>
            string.Equals(validator, other.validator, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is DataVersion other && Equals(other);

        public override int GetHashCode() => validator?.GetHashCode(StringComparison.Ordinal) ?? 0;

        /// <summary>The validator unquoted, or an empty string for <see cref="None"/>.</summary>
        public override string ToString() => validator ?? string.Empty;

        // Hashed a term at a time, so nothing the size of the whole response is ever held at once: the
        // peak is the largest single row rather than the page. These bytes are the wire format.
        static Guid Digest((string Name, object? Value)[] terms)
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            for (var index = 0; index < terms.Length; index++)
            {
                if (index > 0)
                {
                    digest.AppendData(Separator);
                }

                var value = Format(terms[index].Value);

                Append(digest, terms[index].Name);
                digest.AppendData(Colon);
                Append(digest, value.Length.ToString(CultureInfo.InvariantCulture));
                digest.AppendData(Colon);
                Append(digest, value);
            }

            return new Guid(digest.GetHashAndReset());
        }

        static void Append(IncrementalHash digest, string text) => digest.AppendData(Encoding.UTF8.GetBytes(text));

        static string Row(object?[]? fields) =>
            fields is null ? string.Empty : string.Concat(fields.Select(field => Prefixed(Format(field))));

        static string Prefixed(string value) =>
            $"{value.Length.ToString(CultureInfo.InvariantCulture)}:{value}";

        static string Format(object? value) => value switch
        {
            null => string.Empty,
            string text => text,
            bool flag => flag.ToString(),
            DateTime timestamp => timestamp.Ticks.ToString(CultureInfo.InvariantCulture),
            DateTimeOffset timestamp => timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            // Any other ToString is not a documented function of the content, so it could pin the
            // version while the data moves and cache a stale page forever.
            _ => throw new ArgumentException($"A version term cannot be built from {value.GetType()}.", nameof(value))
        };
    }
}