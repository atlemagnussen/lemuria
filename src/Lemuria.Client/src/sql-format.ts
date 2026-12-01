import { format } from 'sql-formatter';

const languages: Record<string, 'transactsql' | 'postgresql'> = {
  sqlserver: 'transactsql',
  postgres: 'postgresql',
};

/** A T-SQL batch separator line: GO, optionally with a count and a trailing comment. Same rule as the server. */
const goLine = /^\s*GO(?:\s+\d+)?\s*(?:--.*)?$/i;

/**
 * Pretty-print SQL for the given provider ("sqlserver" | "postgres"). Only layout changes: keyword case
 * stays as written. For SQL Server, GO lines are kept as they are and each batch is formatted on its own
 * (sql-formatter does not know GO). Throws with the formatter's message when the SQL cannot be parsed.
 */
export function formatSql(sql: string, provider: string): string {
  const language = languages[provider] ?? 'transactsql';
  const fmt = (text: string) => (text.trim() ? format(text, { language, tabWidth: 4, linesBetweenQueries: 1 }) : '');
  if (language !== 'transactsql') return fmt(sql);

  const out: string[] = [];
  let batch: string[] = [];
  const flush = () => {
    const text = fmt(batch.join('\n'));
    if (text) out.push(text);
    batch = [];
  };
  for (const line of sql.replace(/\r\n/g, '\n').split('\n')) {
    if (goLine.test(line)) {
      flush();
      out.push(line.trim());
    } else batch.push(line);
  }
  flush();
  return out.join('\n');
}
