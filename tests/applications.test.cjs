const test = require("node:test");
const assert = require("node:assert/strict");

const base = process.env.APPLICATION_TEST_URL;
const integration = { skip: !base && "Set APPLICATION_TEST_URL to an isolated Kindwell server" };

test("fundraiser drafts persist, validate steps, and reject skipped sections", integration, async () => {
  const csrfResponse = await fetch(`${base}/api/csrf`);
  assert.equal(csrfResponse.status, 200);
  const { token } = await csrfResponse.json();
  let cookies = csrfResponse.headers.getSetCookie().map(value => value.split(";")[0]).join("; ");
  const headers = () => ({ "Content-Type": "application/json", "X-CSRF-TOKEN": token, Cookie: cookies });

  const missing = await fetch(`${base}/api/applications/current`, { headers: { Cookie: cookies } });
  assert.equal(missing.status, 404);

  const created = await fetch(`${base}/api/applications/draft`, { method: "POST", headers: headers(), body: "{}" });
  assert.equal(created.status, 201);
  cookies = [cookies, ...created.headers.getSetCookie().map(value => value.split(";")[0])].filter(Boolean).join("; ");
  const draft = await created.json();
  assert.match(draft.application.reference, /^KW-[A-F0-9]{12}$/);
  assert.equal(draft.application.currentStep, 1);

  const skipped = await fetch(`${base}/api/applications/current`, {
    method: "PUT", headers: headers(),
    body: JSON.stringify({ step: 2, title: "Community help", category: "Community", beneficiaryName: "Local group", beneficiaryCountry: "United States", targetAmount: 100, currency: "USD" })
  });
  assert.equal(skipped.status, 409);

  const invalid = await fetch(`${base}/api/applications/current`, {
    method: "PUT", headers: headers(),
    body: JSON.stringify({ step: 1, name: "Organizer Example", country: "United States", phone: "+1 555 0100", email: "not-an-email" })
  });
  assert.equal(invalid.status, 400);

  const saved = await fetch(`${base}/api/applications/current`, {
    method: "PUT", headers: headers(),
    body: JSON.stringify({ step: 1, name: "Organizer Example", country: "United States", phone: "+1 555 0100", email: "organizer@example.invalid" })
  });
  assert.equal(saved.status, 200);

  const resumed = await fetch(`${base}/api/applications/current`, { headers: { Cookie: cookies } });
  assert.equal(resumed.status, 200);
  const { application } = await resumed.json();
  assert.equal(application.name, "Organizer Example");
  assert.equal(application.email, "organizer@example.invalid");
  assert.equal(application.currentStep, 2);

  const persona = await fetch(`${base}/api/applications/current/persona-link`, { method: "POST", headers: headers(), body: "{}" });
  assert.equal(persona.status, 503);

  const admin = await fetch(`${base}/api/admin/applications`);
  assert.equal(admin.status, 401);
});
