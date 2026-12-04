const test = require("node:test");
const assert = require("node:assert/strict");
const { createHmac } = require("node:crypto");

const base = process.env.ONEPAY_TEST_URL;
const secret = process.env.ONEPAY_TEST_WEBHOOK_SECRET;
const integration = { skip: !(base && secret) && "Set ONEPAY_TEST_URL and ONEPAY_TEST_WEBHOOK_SECRET for an isolated server" };

function signature(body, timestamp, key = secret) {
  const hash = createHmac("sha256", key).update(`${timestamp}.${body}`).digest("hex");
  return `t=${timestamp},v1=${hash}`;
}

test("1pay webhook accepts a valid signed test event and rejects invalid or stale signatures", integration, async () => {
  const body = JSON.stringify({ event: "webhook.test" });
  const now = Math.floor(Date.now() / 1000);
  const send = async sig => fetch(`${base}/api/onepay/webhook`, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-1Pay-Signature-v2": sig },
    body
  });
  assert.equal((await send(signature(body, now))).status, 200);
  assert.equal((await send(signature(body, now, "wrong-secret"))).status, 401);
  assert.equal((await send(signature(body, now - 301))).status, 401);
});

test("1pay paid webhook uses paymentId and retries if the payment is not recorded yet", integration, async () => {
  const timestamp = Math.floor(Date.now() / 1000);
  const send = async payload => {
    const body = JSON.stringify(payload);
    return fetch(`${base}/api/onepay/webhook`, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-1Pay-Signature-v2": signature(body, timestamp) },
      body
    });
  };
  assert.equal((await send({ event: "payment.paid", data: { paymentId: "unknown-test-id" } })).status, 503);
  assert.equal((await send({ event: "payment.paid", data: {} })).status, 400);
});

test("checkout validates input before contacting 1pay", integration, async () => {
  const csrf = await fetch(`${base}/api/csrf`);
  const { token } = await csrf.json();
  const cookie = csrf.headers.get("set-cookie").split(";")[0];
  const response = await fetch(`${base}/api/donations/checkout`, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": token, Cookie: cookie },
    body: JSON.stringify({ slug: "a-brighter-start-for-maya", amount: 99, currency: "USD", email: "donor@example.invalid" })
  });
  assert.equal(response.status, 400);
  assert.match((await response.json()).error, /between \$1 and \$100,000/);
});

test("legacy Paylio webhook remains available for existing payments", integration, async () => {
  const response = await fetch(`${base}/api/paylio/webhook?ref=kw-unknown`, { method: "POST", body: "{}" });
  assert.equal(response.status, 404);
});
