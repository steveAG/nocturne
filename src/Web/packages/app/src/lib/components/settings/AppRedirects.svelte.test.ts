import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { error } from "@sveltejs/kit";
import { page } from "$app/state";
import type { OAuthRedirectSettingsDto } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const mocks = vi.hoisted(() => ({
  getOAuthRedirects: vi.fn(),
  setOAuthRedirects: vi.fn(),
}));

vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getOAuthRedirects: mocks.getOAuthRedirects,
  setOAuthRedirects: mocks.setOAuthRedirects,
}));

import AppRedirects from "./AppRedirects.svelte";

const listed = "https://followers.example/callback";

const rules: OAuthRedirectSettingsDto = {
  presets: [
    {
      id: "claude",
      name: "Claude",
      address: "https://claude.ai/api/mcp/auth_callback",
      enabled: true,
    },
  ],
  allowLoopback: false,
  addresses: [listed],
  allApps: false,
};

const unchanged = {
  presets: ["claude"],
  allowLoopback: false,
  addresses: [listed],
  allApps: false,
};

const toggle = (name: string) => browserPage.getByRole("switch", { name, exact: true });

describe("AppRedirects", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["tenant.settings"];
    page.data.refusedAsDemoSubject = undefined;
    mocks.getOAuthRedirects.mockImplementation(() => remoteQuery(() => rules));
    mocks.setOAuthRedirects.mockResolvedValue(rules);
  });

  it("shows the site's rules", async () => {
    render(AppRedirects);

    await expect.element(toggle("Claude")).toBeChecked();
    await expect.element(toggle("Apps on your computer")).not.toBeChecked();
    await expect.element(toggle("Check all apps")).not.toBeChecked();
    await expect.element(browserPage.getByText(listed)).toBeVisible();
    await expect.element(browserPage.getByText(`${page.url.origin}/mcp`)).toBeVisible();
    await expect
      .element(browserPage.getByText(/If you turn this off[\s\S]*access to change data/))
      .toBeVisible();
  });

  it("copies the assistant address", async () => {
    const write = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    render(AppRedirects);

    await browserPage.getByRole("button", { name: "Copy the assistant address" }).click();

    await vi.waitFor(() => expect(write).toHaveBeenCalledWith(`${page.url.origin}/mcp`));
  });

  it.each([
    ["Claude", { presets: [] }],
    ["Apps on your computer", { allowLoopback: true }],
    ["Check all apps", { allApps: true }],
  ])("saves only the change made with the %s switch", async (name, change) => {
    render(AppRedirects);

    await toggle(name).click();

    await vi.waitFor(() =>
      expect(mocks.setOAuthRedirects).toHaveBeenCalledWith({ ...unchanged, ...change })
    );
  });

  it("adds an address and clears the field", async () => {
    render(AppRedirects);
    const field = browserPage.getByLabelText("Redirect address");

    await field.fill("  https://other.example/cb ");
    await browserPage.getByRole("button", { name: "Add address" }).click();

    await expect.element(field).toHaveValue("");
    expect(mocks.setOAuthRedirects).toHaveBeenCalledWith({
      ...unchanged,
      addresses: [listed, "https://other.example/cb"],
    });
  });

  it("keeps a refused address in the field and says why", async () => {
    mocks.setOAuthRedirects.mockImplementation(async () =>
      error(400, "An address must be a full https address.")
    );
    render(AppRedirects);
    const field = browserPage.getByLabelText("Redirect address");

    await field.fill("http://other.example/cb");
    await browserPage.getByRole("button", { name: "Add address" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toHaveTextContent("An address must be a full https address.");
    await expect.element(field).toHaveValue("http://other.example/cb");
  });

  it("removes an address", async () => {
    render(AppRedirects);

    await browserPage.getByRole("button", { name: `Remove ${listed}` }).click();

    await vi.waitFor(() =>
      expect(mocks.setOAuthRedirects).toHaveBeenCalledWith({ ...unchanged, addresses: [] })
    );
  });

  it("does not let the demo visitor change anything", async () => {
    page.data.refusedAsDemoSubject = true;
    render(AppRedirects);

    await expect.element(toggle("Claude")).toBeDisabled();
    await expect.element(toggle("Check all apps")).toBeDisabled();
    await expect.element(browserPage.getByLabelText("Redirect address")).toBeDisabled();
    await expect
      .element(browserPage.getByRole("button", { name: `Remove ${listed}` }))
      .toBeDisabled();
  });

  it("shows nothing to a member without tenant.settings", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    render(AppRedirects);

    await expect.element(browserPage.getByText("App connections")).not.toBeInTheDocument();
    expect(mocks.getOAuthRedirects).not.toHaveBeenCalled();
  });
});
