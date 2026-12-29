using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>One delivery per contact across tabs, devices and hosts.</summary>
internal sealed class NotificationStore(IDatabase database, PortaqorSettings settings, Registrations registrations) : IRetentionTask
{
    private const int SweepSize = 1000;

    private readonly string[] _namedOnly = [.. registrations.Messages.Values.Where(m => m.NamedRecipientsOnly).Select(m => m.Name)];

    private const string Insert = """
        INSERT INTO portaqor.notification
            (id, environment, site, originator_kind, originator_name, contact_id, message_type, scope, scope_key, roles, contacts, exclude_contact_id, payload,
             message_id, sender_site, message_sender, expires_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, now() + $17::interval)
        """;

    // Search two index ranges per subscription: messages for this contact and shared audiences.
    // Give fresh deliveries priority, reserving one slot for the oldest eligible retry when both queues are busy.
    // Either queue can fill every unused slot in the batch.
    // Shared locks let other contacts claim the same messages while excluding erasure or expiry.
    // Another host can find the same candidates. Only the winner of the conditional upsert returns a row.
    internal static string Claim => """
        WITH filters AS (
            SELECT * FROM unnest($5::text[], $6::text[], $7::text[]) f(message_type, scope, scope_key)
        ), eligible AS NOT MATERIALIZED (
            SELECT m.*, m.xmin AS observed FROM portaqor.notification m
             WHERE m.environment = $1 AND m.site = $2
               AND m.created_at > statement_timestamp() - $8::interval
               AND (m.expires_at IS NULL OR m.expires_at > statement_timestamp())
               AND m.exclude_contact_id IS DISTINCT FROM $3::uuid
               AND (m.message_type <> ALL ($9::text[]) OR (cardinality(m.roles) = 0 AND cardinality(m.contacts) > 0))
               AND ((cardinality(m.roles) = 0 AND cardinality(m.contacts) = 0) OR $3 = ANY(m.contacts) OR m.roles && $4::text[])
        ), fresh AS (
            SELECT n.id, n.created_at, n.observed FROM filters f
              CROSS JOIN (VALUES ($3::uuid), ('00000000-0000-0000-0000-000000000000'::uuid)) a(recipient)
              CROSS JOIN LATERAL (
                SELECT m.id, m.created_at, m.observed
                  FROM eligible m
                 WHERE m.message_type = f.message_type
                   AND coalesce(m.scope, '') = f.scope AND coalesce(m.scope_key, '') = f.scope_key
                   AND CASE WHEN cardinality(m.contacts) = 1 AND cardinality(m.roles) = 0 THEN m.contacts[1]
                            ELSE '00000000-0000-0000-0000-000000000000'::uuid END = a.recipient
                   AND NOT EXISTS (SELECT FROM portaqor.notification_receipt r WHERE r.notification_id = m.id AND r.contact_id = $3 AND r.environment = $1)
                 ORDER BY m.created_at, m.id LIMIT 8
              ) n
             ORDER BY n.created_at, n.id LIMIT 8
        ), retries AS (
            SELECT m.id, m.created_at, m.observed
              FROM portaqor.notification_receipt r JOIN eligible m ON m.id = r.notification_id
              JOIN filters f ON f.message_type = m.message_type AND f.scope = coalesce(m.scope, '') AND f.scope_key = coalesce(m.scope_key, '')
             WHERE r.environment = $1 AND r.site = $2 AND r.contact_id = $3 AND r.acknowledged_at IS NULL
               AND (r.lease_until IS NULL OR r.lease_until <= statement_timestamp())
             ORDER BY r.lease_until NULLS FIRST, m.created_at, m.id LIMIT (SELECT greatest(1, 8 - count(*)) FROM fresh)
        ), batch AS (
            (SELECT * FROM fresh ORDER BY created_at, id LIMIT (SELECT 8 - count(*) FROM retries))
            UNION ALL SELECT * FROM retries
        ), candidates AS (
            -- Erasure may have narrowed an audience between filtering and locking the row.
            SELECT m.id, m.created_at FROM batch n
              JOIN portaqor.notification m ON m.id = n.id AND m.xmin = n.observed
             ORDER BY m.created_at, m.id FOR SHARE OF m SKIP LOCKED
        ), claimed AS (
            INSERT INTO portaqor.notification_receipt AS r (notification_id, environment, site, contact_id, lease, lease_until)
            SELECT id, $1, $2, $3, gen_random_uuid(), clock_timestamp() + interval '30 seconds'
              FROM candidates ORDER BY created_at, id
            ON CONFLICT (notification_id, contact_id) DO UPDATE
                SET lease = EXCLUDED.lease, lease_until = clock_timestamp() + interval '30 seconds'
              WHERE r.acknowledged_at IS NULL AND (r.lease_until IS NULL OR r.lease_until <= clock_timestamp())
            RETURNING notification_id, lease
        )
        SELECT m.id, c.lease, m.message_type, m.scope, m.scope_key, m.payload
          FROM claimed c JOIN portaqor.notification m ON m.id = c.notification_id
         ORDER BY m.created_at, m.id
        """;

    // A release expires the lease immediately. Keep its timestamp so repeated failures
    // move behind older retries, including deliveries abandoned by another tab.
    private const string Settle = """
        UPDATE portaqor.notification_receipt r
           SET acknowledged_at = CASE WHEN lease = ANY($4::uuid[]) THEN clock_timestamp() END,
               lease = CASE WHEN lease = ANY($4::uuid[]) THEN NULL ELSE lease END,
               lease_until = CASE WHEN lease = ANY($5::uuid[]) THEN clock_timestamp()
                                  WHEN lease = ANY($6::uuid[]) THEN clock_timestamp() + interval '30 seconds' END
         WHERE environment = $1 AND site = $2 AND contact_id = $3 AND lease = ANY($4::uuid[] || $5::uuid[] || $6::uuid[])
           AND acknowledged_at IS NULL AND lease_until > clock_timestamp()
           AND EXISTS (SELECT FROM portaqor.notification m WHERE m.id = r.notification_id AND m.created_at > statement_timestamp() - $7::interval
                       AND (m.expires_at IS NULL OR m.expires_at > statement_timestamp()))
        """;

    private const string Sweep = """
        DELETE FROM portaqor.notification WHERE id = ANY (ARRAY(
            SELECT id FROM portaqor.notification WHERE created_at <= now() - $1::interval
             ORDER BY created_at LIMIT $2 FOR UPDATE SKIP LOCKED))
        """;

    private const string Expired = """
        DELETE FROM portaqor.notification WHERE id = ANY (ARRAY(
            SELECT id FROM portaqor.notification WHERE expires_at <= now() ORDER BY expires_at LIMIT $1 FOR UPDATE SKIP LOCKED))
        """;

    public string Name => "notifications";

    public int Lock => 26;

    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public static void Add(UnitOfWork work, SiteRuntime site, Originator originator, Notification notification, MessageStamp? stamp = null)
    {
        var named = originator.Kind is OriginatorKind.System or OriginatorKind.Schedule;
        if (named && !Names.IsRegistration(originator.Name)) throw new InvalidOperationException("A caller or schedule must have a registered name.");
        work.Add(WorkPhase.Write, Insert,
        [
            Parameters.Id(Guid.CreateVersion7()), Parameters.Text(site.Environment.Name), Parameters.Text(site.Name),
            Parameters.Text(JobStarter.Kind(originator)), Parameters.Text(named ? originator.Name : null), Parameters.Id(originator.ContactId),
            Parameters.Text(notification.Type), Parameters.Text(notification.Scope), Parameters.Text(notification.Key),
            Parameters.Texts(notification.Roles ?? []), Ids(notification.Contacts ?? []), Parameters.Id(notification.Exclude),
            Parameters.Json(EventPublisher.Limited(notification.Payload, notification.Type)),
            Parameters.Id(stamp?.Id), Parameters.Text(stamp?.Origin), Parameters.Text(stamp?.Sender), Parameters.Lifetime(stamp?.Lifetime),
        ]);
    }

    public async Task<IReadOnlyList<ClaimedNotice>> ClaimAsync(
        SiteRuntime site, Guid contact, string[] roles, IReadOnlyList<NoticeFilter> filters, CancellationToken cancellationToken)
    {
        if (filters.Count == 0) return [];
        var wanted = filters.Count == 1 ? filters : filters.Distinct().ToArray();
        var types = new string[wanted.Count];
        var scopes = new string[wanted.Count];
        var keys = new string[wanted.Count];
        for (var i = 0; i < wanted.Count; i++)
        {
            var filter = wanted[i];
            types[i] = filter.Type;
            scopes[i] = filter.Scope ?? "";
            keys[i] = filter.Key ?? "";
        }

        return await database.QueryAsync(Claim,
        [
            Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Id(contact), Parameters.Texts(roles),
            Parameters.Texts(types), Parameters.Texts(scopes), Parameters.Texts(keys), Parameters.Time(settings.Retention.Notifications), Parameters.Texts(_namedOnly),
        ], reader => new ClaimedNotice(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.Get<string>(3), reader.Get<string>(4),
            reader.GetFieldValue<byte[]>(5)), cancellationToken);
    }

    public async Task SettleAsync(SiteRuntime site, Guid contact, Guid[] acknowledge, Guid[] release, Guid[] renew, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(Settle, connection)
            {
                Parameters =
                {
                    Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Id(contact),
                    Ids(acknowledge), Ids(release), Ids(renew), Parameters.Time(settings.Retention.Notifications),
                },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Expired) { Parameters = { Parameters.Number(SweepSize) } });
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Sweep)
        {
            Parameters = { Parameters.Time(settings.Retention.Notifications), Parameters.Number(SweepSize) },
        });
        return await batch.ExecuteNonQueryAsync(cancellationToken) >= SweepSize;
    }

    private static NpgsqlParameter<Guid[]> Ids(Guid[] ids) => new() { TypedValue = ids };
}
