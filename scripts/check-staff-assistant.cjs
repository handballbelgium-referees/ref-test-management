/** Browser smoke test of the production UI. Only static build files and synthetic responses are served. */
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { chromium } = require("playwright");

const root = join(
  __dirname,
  "../RefTestManagement.Ui/dist/RefTestManagement.Ui/browser",
);
const origin = "https://reftest.invalid";
const langs = ["en", "nl", "fr", "de"];
const empty = {
  edges: [],
  totalCount: 0,
  pageInfo: { hasNextPage: false, endCursor: null },
};
const queries = {
  GetEnabledLanguages: { enabledLanguages: langs },
  GetScoreConfiguration: { scoreConfiguration: { passingPercentage: 70 } },
  GetRefTests: { refTests: empty },
  GetRefTestTitles: { refTestTitles: empty },
  GetRefTestsAllCounts: Object.fromEntries(
    [
      "all",
      "pending",
      "inProgress",
      "completed",
      "expired",
      "pendingApproval",
      "rejected",
    ].map((key) => [key, { totalCount: 0 }]),
  ),
};

async function exercise(browser, lang, width, mode) {
  const context = await browser.newContext({
    locale: lang,
    viewport: { width, height: 900 },
    serviceWorkers: "block",
  });
  try {
    const page = await context.newPage();
    page.setDefaultTimeout(5000);
    const errors = [];
    let summaries = 0;
    page.on("pageerror", (error) => errors.push(error.message));
    await context.addInitScript(() => {
      localStorage.setItem("cookie-notice-acknowledged", "true");
      window.copies = [];
      Object.defineProperty(navigator, "clipboard", {
        value: {
          writeText: async (text) => {
            window.copies.push(text);
          },
        },
      });
    });
    await context.route("**/*", async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      const path = url.pathname;
      if (url.origin !== origin) {
        errors.push("Unexpected request outside fixture");
        return route.abort();
      }
      if (path === "/graphql") {
        const op = request.postDataJSON();
        if (op?.query?.trim().startsWith("subscription"))
          return route.fulfill({
            contentType: "text/event-stream",
            body: "event: complete\ndata: {}\n\n",
          });
        if (Object.hasOwn(queries, op?.operationName))
          return route.fulfill({ json: { data: queries[op.operationName] } });
        errors.push("Unexpected GraphQL operation " + op?.operationName);
        return route.abort();
      }
      if (request.method() !== "GET") {
        errors.push("Unexpected write");
        return route.abort();
      }
      if (path === "/Account/IsAuthenticated")
        return route.fulfill({ json: true });
      if (path === "/Account/User")
        return route.fulfill({ json: { name: "Example Staff" } });
      if (path === "/Account/Permissions")
        return route.fulfill({
          json:
            mode === "denied"
              ? ["ref-tests:view-list"]
              : ["ref-tests:view-list", "ai-assistant:use"],
        });
      if (path === "/Account/AssistantSummary") {
        summaries++;
        if (mode === "disabled") return route.fulfill({ status: 204 });
        return route.fulfill({
          json: {
            pending: "5–9",
            expired: "50+",
            completed: null,
            inProgress: "4",
            email: "private@example.invalid",
          },
        });
      }
      if (path === "/ref-tests")
        return route.fulfill({ path: join(root, "index.html") });
      if (/^\/[a-zA-Z0-9._/-]+$/.test(path) && !path.includes("..")) {
        try {
          return await route.fulfill({ path: join(root, path) });
        } catch {}
      }
      errors.push("Unexpected resource " + path);
      return route.abort();
    });
    await page.goto(origin + "/ref-tests");
    const panel = page.locator("app-staff-assistant");
    await panel.waitFor({ state: "attached" });
    const summary = panel.locator("summary");
    if (mode !== "enabled") {
      await page.waitForLoadState("networkidle");
      assert.equal(await summary.count(), 0);
      assert.equal(summaries, mode === "disabled" ? 1 : 0);
    } else {
      const words = JSON.parse(
        readFileSync(join(root, "i18n", lang + ".json"), "utf8"),
      ).assistant;
      await summary.focus();
      await page.keyboard.press("Enter");
      const select = panel.getByLabel(words.task, { exact: true });
      const preview = panel.getByLabel(words.preview, { exact: true });
      await select.waitFor();
      assert.equal(await select.locator("option").count(), 8);
      for (const [key, prompt] of Object.entries(words.prompts)) {
        await select.selectOption(key);
        const lines = [prompt, words.guard];
        if (["overview", "analysis"].includes(key))
          lines.push(
            words.context,
            words.pending + " 5–9",
            words.expired + " 50+",
          );
        const expected = lines.join("\n");
        await page.waitForFunction(
          (value) =>
            document.getElementById("assistant-preview")?.value === value,
          expected,
        );
        assert.equal(await preview.inputValue(), expected);
        await panel
          .getByRole("button", { name: words.copy, exact: true })
          .click();
        assert.equal(await page.evaluate(() => window.copies.at(-1)), expected);
      }
      assert.equal(await page.evaluate(() => window.copies.length), 8);
      assert.ok(
        await panel.evaluate((el) => el.scrollWidth <= el.clientWidth),
        "Assistant overflows horizontally",
      );
      assert.equal(summaries, 1);
    }
    assert.deepEqual(errors, []);
    console.log("Passed", lang, width, mode);
  } finally {
    await context.close();
  }
}

(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.CHROMIUM_PATH || undefined,
  });
  try {
    for (const lang of langs)
      for (const width of [390, 1280])
        await exercise(browser, lang, width, "enabled");
    for (const mode of ["denied", "disabled"])
      await exercise(browser, "en", 390, mode);
  } finally {
    await browser.close();
  }
})().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
