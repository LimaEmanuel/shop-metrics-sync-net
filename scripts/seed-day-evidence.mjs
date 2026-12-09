// Semeia `sync_day_evidence` a partir de `sync_ledger`.
//
// Todo dia que o motor TS já sincronizou nasce como `legacy` ("gravado, sem
// conferência contra a plataforma"); dia que estava em `error` nasce
// `failed`. Sem isto, no dia da troca o painel diria "nunca sincronizado"
// para o histórico inteiro — e é justamente a diferença entre "nunca
// tentado" e "tentado" que a tabela existe para guardar.
//
// É `INSERT IGNORE`, idempotente e em lotes mensais: rode quantas vezes
// quiser, e rode de novo na véspera da troca para pegar o que o Next
// sincronizou nesse meio-tempo.
//
//   node mkt-sync/scripts/seed-day-evidence.mjs --dry-run
//   node mkt-sync/scripts/seed-day-evidence.mjs --confirm
//   node mkt-sync/scripts/seed-day-evidence.mjs --confirm --from 2025-01 --to 2026-12

import { execFile } from "node:child_process";
import { mkdtempSync, readFileSync, writeFileSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import path from "node:path";

const exec = promisify(execFile);
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");

function parseEnv(file) {
  const values = {};
  if (!existsSync(file)) return values;
  for (const raw of readFileSync(file, "utf8").split("\n")) {
    const line = raw.trim();
    if (!line || line.startsWith("#") || !line.includes("=")) continue;
    const eq = line.indexOf("=");
    let key = line.slice(0, eq).trim();
    if (key.startsWith("export ")) key = key.slice(7).trim();
    let value = line.slice(eq + 1).trim();
    if ((value.startsWith('"') && value.endsWith('"')) || (value.startsWith("'") && value.endsWith("'")))
      value = value.slice(1, -1);
    values[key] = value;
  }
  return values;
}

function flag(name) {
  return process.argv.includes(name);
}

function arg(name, fallback = null) {
  const i = process.argv.indexOf(name);
  return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}

function clientArgs(databaseUrl) {
  const url = new URL(databaseUrl);
  const ssl = url.searchParams.get("sslaccept") || url.searchParams.get("sslmode") || "";
  const args = [
    "-h", url.hostname,
    "-P", url.port || "3306",
    "-u", decodeURIComponent(url.username),
    "--protocol=tcp",
    "--batch",
    "--raw",
    "--skip-column-names",
  ];
  if (ssl && ssl !== "disable" && ssl !== "false") args.push("--ssl-mode=REQUIRED");
  args.push(decodeURIComponent(url.pathname.replace(/^\//, "")), "-e");
  return { args, password: decodeURIComponent(url.password), host: url.hostname };
}

async function query(databaseUrl, sql) {
  const { args, password, host } = clientArgs(databaseUrl);
  const loopback = host === "127.0.0.1" || host === "localhost" || host === "::1";
  const dir = mkdtempSync(path.join(tmpdir(), "mkt-seed-"));
  const envFile = path.join(dir, "mysql.env");
  writeFileSync(envFile, `MYSQL_PWD=${password}\n`, { mode: 0o600 });
  try {
    const command = loopback
      ? ["exec", "--env-file", envFile, "mkt-sync-mysql", "mysql", "-u", args[args.indexOf("-u") + 1],
         "--batch", "--raw", "--skip-column-names", args.at(-2), "-e", sql]
      : ["run", "--rm", "--env-file", envFile, "mysql:8.4", "mysql", ...args, sql];
    const { stdout } = await exec("docker", command, { maxBuffer: 64 * 1024 * 1024 });
    return stdout.split("\n").filter((line) => line.length > 0);
  } catch (error) {
    throw new Error(String(error.stderr || error.message || error).replaceAll(password, "***"));
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

function monthsBetween(from, to) {
  const out = [];
  let [y, m] = from.split("-").map(Number);
  const [ty, tm] = to.split("-").map(Number);
  while (y < ty || (y === ty && m <= tm)) {
    out.push(`${y}-${String(m).padStart(2, "0")}`);
    m += 1;
    if (m > 12) { m = 1; y += 1; }
  }
  return out;
}

function nextMonth(ym) {
  let [y, m] = ym.split("-").map(Number);
  m += 1;
  if (m > 12) { m = 1; y += 1; }
  return `${y}-${String(m).padStart(2, "0")}`;
}

const dryRun = flag("--dry-run");
const confirmed = flag("--confirm");
if (!dryRun && !confirmed) {
  console.error("Use --dry-run para ver o que seria semeado, ou --confirm para gravar.");
  process.exit(2);
}

const databaseUrl = arg("--url") || parseEnv(path.join(root, ".env.local")).DATABASE_URL;
if (!databaseUrl) {
  console.error("DATABASE_URL não encontrada (.env.local) e --url não informada.");
  process.exit(2);
}
const host = new URL(databaseUrl).hostname;
console.log(`Banco: ${host}${dryRun ? "  (dry-run)" : ""}`);

const bounds = await query(
  databaseUrl,
  "SELECT COALESCE(DATE_FORMAT(MIN(`date`), '%Y-%m'), ''), COALESCE(DATE_FORMAT(MAX(`date`), '%Y-%m'), ''), COUNT(*) FROM `sync_ledger`",
);
const [minYm, maxYm, ledgerRows] = (bounds[0] || "\t\t0").split("\t");
if (!minYm) {
  console.log("`sync_ledger` vazio: nada a semear.");
  process.exit(0);
}

const from = arg("--from", minYm);
const to = arg("--to", maxYm);
const months = monthsBetween(from, to);
console.log(`sync_ledger: ${ledgerRows} linha(s), de ${minYm} a ${maxYm}. Semeando ${months.length} mês(es): ${from} a ${to}.`);

let seeded = 0;
for (const ym of months) {
  const start = `${ym}-01`;
  const end = `${nextMonth(ym)}-01`;
  const sql = dryRun
    ? `SELECT COUNT(*) FROM \`sync_ledger\` l
       LEFT JOIN \`sync_day_evidence\` e
         ON e.account_id = l.account_id AND e.platform = l.platform
        AND e.\`date\` = l.\`date\` AND e.granularity = 'daily'
       WHERE l.\`date\` >= '${start}' AND l.\`date\` < '${end}' AND e.id IS NULL`
    : `INSERT IGNORE INTO \`sync_day_evidence\`
         (\`id\`,\`account_id\`,\`platform\`,\`date\`,\`granularity\`,\`state\`,\`reason_code\`,
          \`settles_at\`,\`run_id\`,\`collector\`,\`written_at\`,\`first_written_at\`,
          \`attempts\`,\`next_retry_at\`)
       SELECT REPLACE(UUID(),'-',''), l.\`account_id\`, l.\`platform\`, l.\`date\`, 'daily',
              CASE l.\`status\` WHEN 'error' THEN 'failed' ELSE 'legacy' END,
              'seed_from_ledger', l.\`last_synced_at\`, REPEAT('0',32), 'ts',
              l.\`last_synced_at\`, l.\`created_at\`, l.\`attempts\`, l.\`next_retry_at\`
         FROM \`sync_ledger\` l
        WHERE l.\`date\` >= '${start}' AND l.\`date\` < '${end}';
       SELECT ROW_COUNT();`;
  const out = await query(databaseUrl, sql);
  const n = Number(out.at(-1) || 0);
  seeded += n;
  if (n > 0) console.log(`  ${ym}: ${n}`);
}

console.log(dryRun ? `Faltam ${seeded} linha(s) de evidência.` : `Semeadas ${seeded} linha(s).`);

const summary = await query(
  databaseUrl,
  "SELECT `state`, COUNT(*) FROM `sync_day_evidence` GROUP BY `state` ORDER BY 2 DESC",
);
for (const line of summary) console.log(`  ${line.replace("\t", ": ")}`);
