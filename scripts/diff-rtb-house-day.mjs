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

function arg(name) {
  const index = process.argv.indexOf(name);
  if (index < 0 || !process.argv[index + 1]) {
    console.error("Uso: node mkt-sync/scripts/diff-rtb-house-day.mjs --account ID --date YYYY-MM-DD");
    process.exit(2);
  }
  return process.argv[index + 1];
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
  const maxBuffer = 64 * 1024 * 1024;
  const dir = mkdtempSync(path.join(tmpdir(), "mkt-diff-"));
  const envFile = path.join(dir, "mysql.env");
  writeFileSync(envFile, `MYSQL_PWD=${password}\n`, { mode: 0o600 });
  try {
    const command = loopback
      ? ["exec", "--env-file", envFile, "mkt-sync-mysql", "mysql", "-u", args[args.indexOf("-u") + 1], "--batch", "--raw", "--skip-column-names", args.at(-2), "-e", sql]
      : ["run", "--rm", "--env-file", envFile, "mysql:8.4", "mysql", ...args, sql];
    const { stdout } = await exec("docker", command, { maxBuffer });
    return stdout.split("\n").filter((line) => line.length > 0);
  } catch (error) {
    const text = String(error.stderr || error.message || error).replaceAll(password, "***");
    throw new Error(text);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

function index(lines) {
  const map = new Map();
  for (const line of lines) {
    const tab = line.indexOf("\t");
    const key = line.slice(0, tab);
    map.set(key, line.slice(tab + 1));
  }
  return map;
}

function compare(label, prodLines, localLines) {
  const prod = index(prodLines);
  const local = index(localLines);
  const keys = [...new Set([...prod.keys(), ...local.keys()])].sort();
  const missingLocal = [];
  const missingProd = [];
  const diffs = [];
  for (const key of keys) {
    const left = prod.get(key);
    const right = local.get(key);
    if (left == null) {
      missingProd.push(key + " local=" + right);
      continue;
    }
    if (right == null) {
      missingLocal.push(key + " produção=" + left);
      continue;
    }
    if (left !== right) diffs.push(key + " produção=" + left + " local=" + right);
  }
  return { label, prod: prod.size, local: local.size, missingLocal, missingProd, diffs };
}

const accountId = arg("--account").replace(/[^A-Za-z0-9_-]/g, "");
const ymd = arg("--date");
if (!/^\d{4}-\d{2}-\d{2}$/.test(ymd) || accountId.length === 0) {
  console.error("Conta ou data inválida.");
  process.exit(2);
}

const dashboard = { ...parseEnv(path.join(root, ".env")), ...parseEnv(path.join(root, ".env.local")) };
const localEnv = parseEnv(path.join(root, "mkt-sync", ".env"));
const productionUrl = dashboard.DATABASE_URL;
const localUrl = localEnv.DATABASE_URL;
if (!productionUrl || !localUrl) {
  console.error("DATABASE_URL de produção fica no .env do dashboard. O local fica em mkt-sync/.env.");
  process.exit(2);
}

const where = `account_id = '${accountId}' AND platform = 'rtb_house' AND date = '${ymd}'`;
const tables = [
  {
    label: "métricas",
    sql: `SELECT CONCAT(granularity, '|', entity_level),
            CONCAT_WS('|', COUNT(*), SUM(impressions), SUM(clicks), SUM(spend), SUM(conversions), SUM(conversion_value))
          FROM ad_metrics WHERE ${where}
          GROUP BY granularity, entity_level ORDER BY 1`,
  },
  {
    label: "conversões",
    sql: `SELECT CONCAT(granularity, '|', conversion_action),
            CONCAT_WS('|', SUM(conversions), SUM(conversion_value))
          FROM ad_conversion_metrics WHERE ${where}
          GROUP BY granularity, conversion_action ORDER BY 1`,
  },
  {
    label: "campanhas do dia",
    sql: `SELECT e.platform_entity_id,
            CONCAT_WS('|', e.name, IFNULL(e.status, ''), IFNULL(JSON_UNQUOTE(JSON_EXTRACT(e.platform_data, '$.advertiserHash')), ''))
          FROM ad_entities e
          JOIN ad_metrics m
            ON m.account_id = e.account_id
           AND m.platform = e.platform
           AND m.campaign_platform_id = e.platform_entity_id
           AND m.date = '${ymd}'
          WHERE e.account_id = '${accountId}'
            AND e.platform = 'rtb_house'
            AND e.entity_type = 'campaign'
          GROUP BY e.platform_entity_id, e.name, e.status, e.platform_data
          ORDER BY 1`,
  },
];

let failed = 0;
console.log(`Conta ${accountId} ${ymd}. A diferença é o relatório; a produção não é tratada como gabarito.`);
for (const table of tables) {
  const [prod, local] = await Promise.all([query(productionUrl, table.sql), query(localUrl, table.sql)]);
  const report = compare(table.label, prod, local);
  console.log(
    `${table.label}: produção ${report.prod}, local ${report.local}. Só na produção: ${report.missingLocal.length}. Só no local: ${report.missingProd.length}. Divergentes: ${report.diffs.length}.`,
  );
  for (const line of report.missingLocal.slice(0, 15)) console.log(`  falta no local ${line}`);
  for (const line of report.missingProd.slice(0, 15)) console.log(`  sobra no local ${line}`);
  for (const line of report.diffs.slice(0, 15)) console.log(`  diverge ${line}`);
  if (report.missingLocal.length + report.missingProd.length + report.diffs.length > 0) failed += 1;
}

process.exit(failed === 0 ? 0 : 1);
