using System.Text.Json;
using Portaqor.Echo;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationChangeSweepTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Watching_private_pairs_avoids_rereading_every_viewer_for_each_pair()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            SELECT 'main','customers','order','a',gen_random_uuid(),gen_random_uuid(), now() + interval '1 hour'
              FROM generate_series(1,1000);
            INSERT INTO portaqor.conversation_control (environment, site, scope, scope_key, id, recipients, observe, authors,
                remember, retention, remaining)
            SELECT 'main','customers','order','a',gen_random_uuid(),'{}',true,false,'0','1 hour',ARRAY[viewer_id, other]
              FROM (SELECT viewer_id, lead(viewer_id) OVER (ORDER BY viewer_id) AS other FROM portaqor.live_presence) pairs
             WHERE other IS NOT NULL;
            ANALYZE portaqor.live_presence;
            ANALYZE portaqor.conversation_control
            """);

        var plan = (string)(await test.ScalarAsync("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + ConversationChanges.Sweep))!;
        var blocks = Blocks(plan);
        TestContext.Current.TestOutputHelper?.WriteLine($"999 observed pairs used {blocks} blocks.");
        Assert.True(blocks < 12000, plan);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.conversation_change"));
    }

    [Fact]
    public async Task Workers_check_delivery_order_only_for_their_own_targets()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, expires_at)
            SELECT 'main','partners','order','a',gen_random_uuid(),'Opened',now() + interval '1 hour' FROM generate_series(1,10000);
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, expires_at, available)
            SELECT 'main','customers','order','a',room.id,event.kind,now() + interval '1 hour',event.available
              FROM (SELECT gen_random_uuid() AS id) room
              CROSS JOIN (VALUES ('Opened',now() + interval '1 minute'), ('Ended',now())) event(kind,available)
             ORDER BY event.available DESC;
            ANALYZE portaqor.conversation_change
            """);

        // A foreign backlog must not cause one index lookup per change. The pending retry
        // still prevents the later event for the same room from overtaking it.
        var plan = (string)(await test.ScalarAsync("SET plan_cache_mode = force_generic_plan; PREPARE claim AS " + ConversationChanges.Claim + """
            ;
            EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) EXECUTE claim('{main}', '{customers}', '{order}')
            """))!;
        var blocks = Blocks(plan);
        TestContext.Current.TestOutputHelper?.WriteLine($"10,000 foreign callbacks used {blocks} blocks.");
        Assert.True(blocks < 1000, plan);
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.conversation_change WHERE available > now()"));
    }

    private static int Blocks(string plan)
    {
        using var document = JsonDocument.Parse(plan);
        var root = document.RootElement[0].GetProperty("Plan");
        return root.GetProperty("Shared Hit Blocks").GetInt32() + root.GetProperty("Shared Read Blocks").GetInt32();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(20)]
    [InlineData(21)]
    public async Task Only_the_last_lease_for_a_visit_on_this_key_causes_one_departure(int size)
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            SELECT 'main','customers','order','a',gen_random_uuid(),gen_random_uuid(),now() + interval '1 hour'
              FROM generate_series(1,$1::integer)
            """, Parameters.Number(size));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.conversation_control (environment, site, scope, scope_key, id, recipients, observe, authors,
                remember, retention, remaining)
            SELECT 'main','customers','order','a',gen_random_uuid(),'{}',true,false,'0','1 hour',array_agg(viewer_id)
              FROM portaqor.live_presence
            """);
        var visit = (Guid)(await test.ScalarAsync("SELECT viewer_id FROM portaqor.live_presence LIMIT 1"))!;
        await test.ExecuteAsync("""
            UPDATE portaqor.live_presence SET expires_at = now() - interval '1 minute' WHERE viewer_id = $1
            """, Parameters.Id(visit));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at, viewer_id)
            SELECT environment,site,scope,k,contact_id,gen_random_uuid(),now() + interval '1 hour',viewer_id
              FROM portaqor.live_presence CROSS JOIN (VALUES ('a'), ('b')) keys(k) WHERE viewer_id = $1
            """, Parameters.Id(visit));
        await test.ExecuteAsync(ConversationChanges.Sweep);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.conversation_change"));

        await test.ExecuteAsync("DELETE FROM portaqor.live_presence WHERE viewer_id = $1 AND scope_key = 'a' AND expires_at > now()", Parameters.Id(visit));
        await test.ExecuteAsync(ConversationChanges.Sweep);
        await test.ExecuteAsync(ConversationChanges.Sweep);
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.conversation_change"));
        Assert.Equal(visit, await test.ScalarAsync("SELECT viewer FROM portaqor.conversation_change WHERE kind = 'Left' AND scope_key = 'a'"));
        Assert.Equal(size - 1, await test.ScalarAsync("SELECT cardinality(remaining) FROM portaqor.conversation_control"));
    }
}
