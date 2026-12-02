using Lemuria.Server.Query;

namespace Lemuria.Server.Tests;

public class WriteGuardTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders")]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT * FROM x")]
    [InlineData("SELECT 'DELETE FROM t' AS s")]
    [InlineData("SELECT [update], \"drop\" FROM t")]
    [InlineData("-- DROP TABLE t\nSELECT 1")]
    [InlineData("/* outer /* DELETE */ still comment */ SELECT 1")]
    [InlineData("SELECT updated_at, created_by FROM t")]
    [InlineData("SELECT $$ INSERT $$, $tag$ DROP $tag$")]
    [InlineData("SELECT * FROM t WHERE id = $1")]
    [InlineData("SELECT * INTO #tmp FROM t; INSERT INTO #tmp VALUES (1); UPDATE #tmp SET a = 1; DELETE FROM #tmp; DROP TABLE IF EXISTS #tmp")]
    [InlineData("DECLARE @t TABLE (a int); INSERT @t VALUES (1); UPDATE @t SET a = 2; DELETE @t")]
    [InlineData("SET NOCOUNT ON; USE master; SELECT 1")]
    public void Allows_reads(string sql) => Assert.Null(WriteGuard.FindWrite(sql));

    [Theory]
    [InlineData("INSERT INTO t VALUES (1)", "INSERT")]
    [InlineData("update t set a = 1", "UPDATE")]
    [InlineData("WITH x AS (SELECT 1 AS id) DELETE FROM t WHERE id IN (SELECT id FROM x)", "DELETE")]
    [InlineData("SELECT * INTO dbo.Copy FROM t", "INTO")]
    [InlineData("MERGE t USING s ON t.id = s.id WHEN MATCHED THEN DELETE;", "MERGE")]
    [InlineData("TRUNCATE TABLE t", "TRUNCATE")]
    [InlineData("DROP TABLE dbo.Orders", "DROP")]
    [InlineData("CREATE FUNCTION f() RETURNS int AS $$ SELECT 1 $$ LANGUAGE sql", "CREATE")]
    [InlineData("ALTER TABLE t ADD c int", "ALTER")]
    [InlineData("EXEC dbo.DoStuff", "EXEC")]
    [InlineData("DO $$ BEGIN DELETE FROM t; END $$", "DO")]
    [InlineData("SELECT 1 UPDATE t SET a = 1", "UPDATE")]
    [InlineData("GRANT SELECT ON t TO bob", "GRANT")]
    [InlineData("COPY t FROM '/tmp/x.csv'", "COPY")]
    public void Blocks_writes(string sql, string keyword) => Assert.Equal(keyword, WriteGuard.FindWrite(sql)?.Keyword);

    [Fact]
    public void Reports_the_line()
    {
        var hit = WriteGuard.FindWrite("SELECT 1\n/* a\ncomment */\nSELECT 'x\ny'\nDELETE FROM t");
        Assert.Equal(6, hit?.Line);
    }
}
