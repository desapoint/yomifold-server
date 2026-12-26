using MangaOrganizer.Server;
using Microsoft.Data.Sqlite;

internal static class WorkLinkSmoke
{
    internal static void Run(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var signer = new string('a', 64);
        var digest = new string('b', 64);
        var other = new string('c', 64);
        cmd.Parameters.AddWithValue("$signer", signer);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.Parameters.AddWithValue("$other", other);
        cmd.CommandText = """
            INSERT INTO catalog_work(id,first_key) VALUES ('link-a','link-a'),('link-b','link-b'),('link-c','link-c');
            INSERT INTO native_extension_installed VALUES
            ('org.synthetic.links','repo','https://example.invalid','Synthetic',1,'1','1.4',$signer,$digest,
            '[{"id":"9223372036854775807"},{"id":"-9223372036854775808"}]','now','verified-stored-runtime-unavailable');
            """;
        cmd.ExecuteNonQuery();
        var source = new DiscoverySource("org.synthetic.links", signer, "9223372036854775807", digest);
        var page = new DiscoveryResult(source, DiscoveryStatus.Success,
            new DiscoveryPage([new("/manga/A", "Example")], false));
        var selected = page.SelectItem("/manga/A") ?? throw new Exception("Missing reviewed result");
        void Expect(ExtensionSelection input, string target, WorkLinkOutcome status, string? resolved = null)
        {
            var result = ExtensionWorkLinks.Attach(tx, target, input);
            if (result != new WorkLinkResult(status, resolved)) throw new Exception($"Unexpected association {result}");
        }
        Expect(selected, "missing", WorkLinkOutcome.Unavailable);
        Expect(selected with { Source = source with { SourceId = "123" } }, "link-a", WorkLinkOutcome.Unavailable);
        Expect(selected, "link-a", WorkLinkOutcome.Added, "link-a");
        Expect(selected, "link-a", WorkLinkOutcome.AlreadyLinked, "link-a");
        Expect(selected, "link-b", WorkLinkOutcome.Conflict);
        Expect(selected with { Source = source with { SourceId = "-9223372036854775808" } },
            "link-a", WorkLinkOutcome.Added, "link-a");
        Expect(selected with { RemoteId = "/manga/a" }, "link-b", WorkLinkOutcome.Added, "link-b");
        cmd.CommandText = """
            INSERT INTO catalog_work_redirect VALUES ('link-a','link-c');
            UPDATE native_extension_installed SET sha256=$other WHERE package_name='org.synthetic.links';
            """;
        cmd.ExecuteNonQuery();
        Expect(selected, "link-c", WorkLinkOutcome.Unavailable);
        Expect(selected with { Source = source with { PackageSha256 = other } }, "link-c", WorkLinkOutcome.AlreadyLinked, "link-c");
        cmd.CommandText = "UPDATE native_extension_installed SET signer=$other WHERE package_name='org.synthetic.links'";
        cmd.ExecuteNonQuery();
        Expect(selected with { Source = source with { Signer = other, PackageSha256 = other } },
            "link-c", WorkLinkOutcome.Conflict);
        cmd.CommandText = "DELETE FROM native_extension_installed WHERE package_name='org.synthetic.links'";
        cmd.ExecuteNonQuery();
        Expect(selected, "link-a", WorkLinkOutcome.Unavailable);
        cmd.CommandText = "SELECT COUNT(*) FROM extension_work_link WHERE package_sha256=$digest AND signer=$signer";
        if ((long)cmd.ExecuteScalar()! != 3) throw new Exception("Original provenance lost");
        tx.Rollback();
        using var check = db.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM extension_work_link";
        if ((long)check.ExecuteScalar()! != 0) throw new Exception("Association rollback failed");
        Console.WriteLine("Passed reviewed multi-source work links, redirects, conflicts, provenance and rollback.");
    }
}
