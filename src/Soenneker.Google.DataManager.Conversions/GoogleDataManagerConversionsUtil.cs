using Soenneker.Google.DataManager.Conversions.Abstract;
using Soenneker.Google.DataManager.Client.Abstract;
using Google.Apis.DataManager.v1;
using Google.Apis.DataManager.v1.Data;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Google.DataManager.Conversions;

public sealed class GoogleDataManagerConversionsUtil : IGoogleDataManagerConversionsUtil
{
    private readonly IGoogleDataManagerClientUtil _client;
    private const int _maxEvents = 2000;

    public GoogleDataManagerConversionsUtil(IGoogleDataManagerClientUtil client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public Event CreateEvent(SaleConversion sale)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentException.ThrowIfNullOrWhiteSpace(sale.TransactionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sale.Currency);
        if (sale.Timestamp == default)
            throw new ArgumentException("A conversion timestamp is required.", nameof(sale));
        if (sale.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(sale), "Sale value cannot be negative.");
        string currency = sale.Currency;
        if (currency.Length != 3 || currency.AsSpan().ContainsAnyExceptInRange('A', 'Z'))
        {
            Span<char> code = stackalloc char[3];
            if (currency.AsSpan().Trim().ToUpperInvariant(code) != 3 || code.ContainsAnyExceptInRange('A', 'Z'))
                throw new ArgumentException("Currency must be a three-letter ISO 4217 code.", nameof(sale));
            currency = new string(code);
        }
        if (sale.EventSource is not ("WEB" or "APP" or "IN_STORE" or "PHONE" or "MESSAGE" or "OTHER"))
            throw new ArgumentException("Specify the actual conversion event source.", nameof(sale));

        List<UserIdentifier>? identifiers = null;
        if (sale.Email != null)
            (identifiers ??= new List<UserIdentifier>(2)).Add(new UserIdentifier { EmailAddress = HashEmail(sale.Email) });
        if (sale.PhoneNumber != null)
            (identifiers ??= new List<UserIdentifier>(2)).Add(new UserIdentifier { PhoneNumber = HashPhone(sale.PhoneNumber) });
        string? gclid = Clean(sale.Gclid), gbraid = Clean(sale.Gbraid), wbraid = Clean(sale.Wbraid);
        bool hasClick = gclid != null || gbraid != null || wbraid != null;
        if (!hasClick && identifiers == null)
            throw new ArgumentException("At least one click identifier, email, or phone number is required.",
                nameof(sale));

        return new Event
        {
            TransactionId = sale.TransactionId,
            EventTimestampRaw = FormatTimestamp(sale.Timestamp),
            ConversionValue = (double)sale.Value,
            Currency = currency,
            EventSource = sale.EventSource,
            AdIdentifiers = hasClick ? new AdIdentifiers { Gclid = gclid, Gbraid = gbraid, Wbraid = wbraid } : null,
            UserData = identifiers != null ? new UserData { UserIdentifiers = identifiers } : null,
            Consent = sale.Consent
        };
    }

    public async Task<IngestEventsResponse> Upload(string fileName, IngestEventsRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(request);
        if (request.Events.Count is < 1 or > _maxEvents)
            throw new ArgumentException("A request must contain 1–2,000 events. Use UploadBatches for larger uploads.",
                nameof(request));
        DataManagerService client = await _client.Get(fileName, cancellationToken).ConfigureAwait(false);
        return await client.Events.Ingest(request).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ConversionUploadBatch> UploadBatches(string fileName, IngestEventsRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(request);
        // Snapshot list membership so input indices stay stable between awaits.
        Event[] events = request.Events.ToArray();
        Destination[] destinations = request.Destinations.ToArray();
        for (int start = 0; start < events.Length; start += _maxEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(_maxEvents, events.Length - start);
            var batch = new IngestEventsRequest
            {
                Destinations = destinations,
                Events = events.Length == count ? events : new ArraySegment<Event>(events, start, count),
                Consent = request.Consent,
                Encoding = request.Encoding,
                EncryptionInfo = request.EncryptionInfo,
                ValidateOnly = request.ValidateOnly
            };
            IngestEventsResponse response = await Upload(fileName, batch, cancellationToken).ConfigureAwait(false);
            yield return new ConversionUploadBatch(start, count, response);
        }
    }

    public async Task<RetrieveRequestStatusResponse> GetStatus(string fileName, string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        cancellationToken.ThrowIfCancellationRequested();
        DataManagerService client = await _client.Get(fileName, cancellationToken).ConfigureAwait(false);
        RequestStatusResource.RetrieveRequest request = client.RequestStatus.Retrieve();
        request.RequestId = requestId;
        return await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Validate(IngestEventsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Destinations == null || request.Destinations.Count == 0 || ContainsNull(request.Destinations))
            throw new ArgumentException("At least one non-null destination is required.", nameof(request));
        if (request.Events == null || ContainsNull(request.Events))
            throw new ArgumentException("Events must be a non-null list with no null entries.", nameof(request));
        if (request.Encoding is not ("HEX" or "BASE64") &&
            request.Events.Any(e => e.UserData != null || e.ThirdPartyUserData != null))
            throw new ArgumentException("User data requires explicit HEX or BASE64 encoding.", nameof(request));
    }

    private static bool ContainsNull<T>(IList<T> items) where T : class =>
        items switch
        {
            T[] array => Array.IndexOf(array, null!) >= 0,
            List<T> list => list.Contains(null!),
            ArraySegment<T> segment when segment.Array is not null =>
                Array.IndexOf(segment.Array, null!, segment.Offset, segment.Count) >= 0,
            _ => items.Any(static item => item is null)
        };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatTimestamp(DateTimeOffset timestamp)
    {
        // The SDK uses UTC with 0, 3, 6 or 9 fractional digits. Round-trip formatting supplies seven.
        DateTime utc = timestamp.UtcDateTime;
        Span<char> text = stackalloc char[30];
        utc.TryFormat(text, out _, "O", System.Globalization.CultureInfo.InvariantCulture);
        long fraction = utc.Ticks % TimeSpan.TicksPerSecond;
        int end = fraction == 0 ? 19 : fraction % TimeSpan.TicksPerMillisecond == 0 ? 23 :
            fraction % TimeSpan.TicksPerMicrosecond == 0 ? 26 : 29;
        if (end == 29)
        {
            text[27] = '0';
            text[28] = '0';
        }
        text[end] = 'Z';
        return new string(text[..(end + 1)]);
    }

    private static string HashEmail(string value)
    {
        char[]? rented = null;
        Span<char> chars = value.Length <= 384 ? stackalloc char[value.Length] : (rented = ArrayPool<char>.Shared.Rent(value.Length));
        try
        {
            int length = 0;
            foreach (char c in value)
                if (!char.IsWhiteSpace(c)) chars[length++] = c;
            Span<char> compact = chars[..length];
            scoped ReadOnlySpan<char> email;
            scoped Span<char> lower;
            if (Ascii.IsValid(compact))
            {
                Ascii.ToLowerInPlace(compact, out _);
                email = compact;
            }
            else if (length <= 384)
            {
                lower = stackalloc char[length];
                int writtenLower = compact.ToLowerInvariant(lower);
                email = writtenLower >= 0 ? lower[..writtenLower] : new string(compact).ToLowerInvariant();
            }
            else
                email = new string(compact).ToLowerInvariant();
            int at = email.IndexOf('@');
            if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
                throw new ArgumentException("Email must be a raw email address.", nameof(value));
            if (email[(at + 1)..] is not ("gmail.com" or "googlemail.com"))
                return Hash(email);

            int written = 0;
            foreach (char c in email[..at])
            {
                if (c == '+') break;
                if (c != '.') chars[written++] = c;
            }
            if (written == 0)
                throw new ArgumentException("Email local part is empty after normalization.", nameof(value));
            email[at..].CopyTo(chars[written..]);
            return Hash(chars[..(written + email.Length - at)]);
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented, clearArray: true);
        }
    }

    private static string HashPhone(string value)
    {
        ReadOnlySpan<char> phone = value.AsSpan().Trim();
        if (phone.Length is < 3 or > 16 || phone[0] != '+' || phone[1] == '0' || phone[1..].ContainsAnyExceptInRange('0', '9'))
            throw new ArgumentException("Phone number must use E.164 format, including + and country code.",
                nameof(value));
        return Hash(phone);
    }

    private static string Hash(ReadOnlySpan<char> value)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        int length = value.Length <= 170 ? value.Length * 3 : Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length));
        try
        {
            int written = Encoding.UTF8.GetBytes(value, bytes);
            SHA256.HashData(bytes[..written], digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
}
