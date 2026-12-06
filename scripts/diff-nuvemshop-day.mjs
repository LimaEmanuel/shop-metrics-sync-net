import { execFile } from "node:child_process";
import { mkdtempSync, readFileSync, writeFileSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { promisify } from "node:util";
import { DateTime } from "luxon";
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
    console.error("Uso: node mkt-sync/scripts/diff-nuvemshop-day.mjs --account ID --date YYYY-MM-DD");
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

function money(value) {
  if (value === "" || value === "NULL" || value == null) return null;
  return Math.round(Number(value) * 100) / 100;
}

function near(left, right) {
  if (left == null && right == null) return true;
  if (left == null || right == null) return false;
  return Math.abs(left - right) <= 0.01;
}

const accountId = arg("--account");
const ymd = arg("--date");
const dashboard = { ...parseEnv(path.join(root, ".env")), ...parseEnv(path.join(root, ".env.local")) };
const localEnv = parseEnv(path.join(root, "mkt-sync", ".env"));
const productionUrl = dashboard.DATABASE_URL;
const localUrl = localEnv.DATABASE_URL;
if (!productionUrl || !localUrl) {
  console.error("DATABASE_URL de produção fica no .env do dashboard. O local fica em mkt-sync/.env.");
  process.exit(2);
}

const zoneRows = await query(localUrl, `SELECT timezone FROM accounts WHERE id = '${accountId.replaceAll("'", "")}' LIMIT 1`);
const zone = zoneRows[0]?.split("\t")[0] || "America/Sao_Paulo";
const start = DateTime.fromISO(ymd, { zone }).startOf("day").toUTC().toISO({ suppressMilliseconds: false });
const end = DateTime.fromISO(ymd, { zone }).endOf("day").toUTC().toISO({ suppressMilliseconds: false });
const fromSql = start.replace("T", " ").replace("Z", "");
const toSql = end.replace("T", " ").replace("Z", "");
const account = accountId.replaceAll("'", "");
const where = `account_id = '${account}' AND platform = 'nuvemshop' AND ordered_at >= '${fromSql}' AND ordered_at <= '${toSql}'`;
const itemWhere = `o.account_id = '${account}' AND o.platform = 'nuvemshop' AND o.ordered_at >= '${fromSql}' AND o.ordered_at <= '${toSql}'`;

const orderSql = `
  SELECT external_order_id, IFNULL(status,''), IFNULL(status_description,''), IFNULL(hostname,''),
         IFNULL(sales_channel,''), IFNULL(total_value,''), IFNULL(items_total,''),
         IFNULL(discounts_total,''), IFNULL(shipping_total,''), IFNULL(coupon_codes,'')
  FROM ecommerce_orders
  WHERE ${where}
  ORDER BY external_order_id`;

const itemSql = `
  SELECT o.external_order_id, i.line_index, IFNULL(i.sku,''), i.quantity,
         IFNULL(i.total_value,''), IFNULL(i.discount_value,''), IFNULL(i.name,'')
  FROM ecommerce_order_items i
  JOIN ecommerce_orders o ON o.id = i.order_id
  WHERE ${itemWhere}
  ORDER BY o.external_order_id, i.line_index`;

function indexOrders(lines) {
  const map = new Map();
  for (const line of lines) {
    const [id, status, statusDescription, hostname, channel, total, items, discounts, shipping, coupons] = line.split("\t");
    map.set(id, {
      status,
      statusDescription,
      hostname,
      channel,
      total: money(total),
      items: money(items),
      discounts: money(discounts),
      shipping: money(shipping),
      coupons,
    });
  }
  return map;
}

function indexItems(lines) {
  const map = new Map();
  for (const line of lines) {
    const [id, lineIndex, sku, quantity, total, discount, name] = line.split("\t");
    const rows = map.get(id) ?? [];
    rows.push(`${lineIndex}|${sku}|${quantity}|${money(total)}|${money(discount)}|${name}`);
    map.set(id, rows);
  }
  return map;
}

const [prodOrders, localOrders, prodItems, localItems] = await Promise.all([
  query(productionUrl, orderSql).then(indexOrders),
  query(localUrl, orderSql).then(indexOrders),
  query(productionUrl, itemSql).then(indexItems),
  query(localUrl, itemSql).then(indexItems),
]);

const ids = new Set([...prodOrders.keys(), ...localOrders.keys()]);
const missingLocal = [];
const missingProd = [];
const diffs = [];
for (const id of [...ids].sort()) {
  const prod = prodOrders.get(id);
  const local = localOrders.get(id);
  if (!prod) {
    missingProd.push(id);
    continue;
  }
  if (!local) {
    missingLocal.push(id);
    continue;
  }
  const fields = [];
  for (const key of ["status", "statusDescription", "hostname", "channel", "coupons"]) {
    if (prod[key] !== local[key]) fields.push(key);
  }
  for (const key of ["total", "items", "discounts", "shipping"]) {
    if (!near(prod[key], local[key])) fields.push(key);
  }
  const prodItem = (prodItems.get(id) ?? []).join(";");
  const localItem = (localItems.get(id) ?? []).join(";");
  if (prodItem !== localItem) fields.push("itens");
  if (fields.length > 0) diffs.push(`${id}: ${fields.join(", ")}`);
}

console.log(`Conta ${accountId} ${ymd} (${zone})`);
console.log(`Produção ${prodOrders.size} pedido(s), local ${localOrders.size}.`);
console.log(`Só na produção: ${missingLocal.length}. Só no local: ${missingProd.length}. Divergentes: ${diffs.length}.`);
for (const id of missingLocal.slice(0, 20)) console.log(`  falta no local ${id}`);
for (const id of missingProd.slice(0, 20)) console.log(`  sobra no local ${id}`);
for (const line of diffs.slice(0, 20)) console.log(`  ${line}`);
process.exit(missingLocal.length + missingProd.length + diffs.length === 0 ? 0 : 1);
