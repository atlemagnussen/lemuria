// Run: npm test
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { formatSql } from './sql-format.ts';

test('formats a one-line T-SQL query', () => {
  assert.equal(
    formatSql('select a.Id, b.Name from dbo.A a join [dbo].[B] b on b.Id = a.BId where a.X = @p1 order by b.Name', 'sqlserver'),
    [
      'select',
      '    a.Id,',
      '    b.Name',
      'from',
      '    dbo.A a',
      '    join [dbo].[B] b on b.Id = a.BId',
      'where',
      '    a.X = @p1',
      'order by',
      '    b.Name',
    ].join('\n'),
  );
});

test('keeps GO lines and formats each batch', () => {
  const out = formatSql('select 1\nGO\nselect 2 -- two\ngo 3', 'sqlserver');
  assert.equal(out, 'select\n    1\nGO\nselect\n    2 -- two\ngo 3');
});

test('formats PostgreSQL', () => {
  assert.equal(formatSql('select x::int from t limit 5', 'postgres'), 'select\n    x::int\nfrom\n    t\nlimit\n    5');
});

test('throws on SQL it cannot parse', () => {
  assert.throws(() => formatSql('select (1', 'sqlserver'));
});
