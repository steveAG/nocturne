import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";

const { clientInfo, consent, goto } = vi.hoisted(() => ({
  clientInfo: { answer: undefined as unknown, failure: undefined as unknown },
  consent: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("../oauth.remote", async () => {
  const { remoteForm } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getClientInfo: (args: { scope: string }) =>
      remoteQuery(
        () =>
          typeof clientInfo.answer === "function" ? clientInfo.answer(args) : clientInfo.answer,
        { error: () => clientInfo.failure }
      ),
    consentForm: remoteForm((data: unknown) => consent(data)),
  };
});

import ConsentPage from "./+page.svelte";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

const approve = () => browserPage.getByRole("button", { name: "Approve" });

describe("consent approval", () => {
  beforeEach(() => {
    page.data.isHandedOffSession = false;
    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=treatments.readwrite&code_challenge=abc"
    ) as typeof page.url;
    clientInfo.answer = undefined;
    clientInfo.failure = undefined;
  });

  it("tells the person an assistant passes what it receives to its provider, and no other app", async () => {
    clientInfo.answer = { clientId: "trio", displayName: "Trio", isKnown: true, deletionAccess: "None" };
    const disclosure = browserPage.getByText(
      "This assistant sends the data it receives to its provider."
    );

    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=glucose.read&code_challenge=abc&resource=https%3A%2F%2Fdev.localhost%2Fmcp"
    ) as typeof page.url;
    const withResource = render(ConsentPage);
    await expect.element(disclosure).toBeVisible();
    withResource.unmount();

    page.url = new URL(
      "http://localhost/oauth/consent?client_id=trio&redirect_uri=trio%3A%2F%2Fcb&scope=glucose.read&code_challenge=abc"
    ) as typeof page.url;
    render(ConsentPage);
    await expect.element(approve()).toBeVisible();
    await expect.element(disclosure).not.toBeInTheDocument();
  });

  it("keeps Approve disabled until the API says what the app can delete", async () => {
    render(ConsentPage);

    await expect.element(approve()).toBeVisible();
    await expect.element(approve()).toBeDisabled();
    await expect
      .element(browserPage.getByText("This app cannot delete your data."))
      .not.toBeInTheDocument();
  });

  it("enables Approve beside the deletion disclosure once it is known", async () => {
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    render(ConsentPage);

    await expect
      .element(
        browserPage.getByText("This app can change and delete the data in the categories above.")
      )
      .toBeVisible();
    await expect.element(approve()).toBeEnabled();
  });

  it("shows the error state, with nothing to approve, when the app details do not load", async () => {
    clientInfo.failure = new Error("client-info failed");
    render(ConsentPage);

    await expect
      .element(browserPage.getByText("Could not load the details of this app."))
      .toBeVisible();
    await expect.element(approve()).not.toBeInTheDocument();
  });

  it("offers a session opened from a sign-in link the sign-in, in place of Approve and Deny", async () => {
    page.data.isHandedOffSession = true;
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    const prompt = vi.spyOn(confirmIdentity, "request").mockResolvedValue(false);
    render(ConsentPage);

    await expect
      .element(browserPage.getByText("Sign in again to approve or deny this app."))
      .toBeVisible();
    await expect.element(approve()).not.toBeInTheDocument();
    await expect.element(browserPage.getByRole("button", { name: "Deny" })).not.toBeInTheDocument();

    await browserPage.getByRole("button", { name: "Sign in" }).click();
    expect(prompt).toHaveBeenCalledOnce();
    prompt.mockRestore();
  });

  it("shows why the server refused, and keeps Approve usable", async () => {
    consent.mockRejectedValueOnce({
      status: 400,
      body: { message: "The redirect address is not allowed" },
    });
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "ReadWrite",
    };
    render(ConsentPage);

    await approve().click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toHaveTextContent("The redirect address is not allowed");
    await expect.element(approve()).toBeEnabled();
  });
});

describe("choosing what to approve", () => {
  const readings = "View glucose readings";
  const therapy = "View therapy settings";
  const treatments = "View treatments";
  const box = (name: string) => browserPage.getByRole("checkbox", { name, exact: true });

  function ask(scope: string, existing?: string) {
    const params = new URLSearchParams({
      client_id: "trio",
      redirect_uri: "trio://cb",
      code_challenge: "abc",
      scope,
      ...(existing && { existing_scopes: existing }),
    });
    page.url = new URL(`http://localhost/oauth/consent?${params}`) as typeof page.url;
    render(ConsentPage);
  }

  /** What the Approve form posted. */
  async function approved(button = approve()): Promise<{ scope: string; offered_scope: string }> {
    await button.click();
    await expect.poll(() => consent.mock.calls.length).toBe(1);
    return consent.mock.calls[0][0];
  }

  beforeEach(() => {
    consent.mockReset();
    page.data.isHandedOffSession = false;
    clientInfo.failure = undefined;
    clientInfo.answer = {
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: "None",
    };
  });

  it("ticks every requested scope on a first consent and posts only the ones left ticked", async () => {
    ask("glucose.read therapy.read");
    await expect.element(box(readings)).toBeChecked();
    await expect.element(box(therapy)).toBeChecked();

    await box(therapy).click();
    const posted = await approved();

    expect(posted.scope).toBe("glucose.read");
    expect(posted.offered_scope).toBe("glucose.read therapy.read");
  });

  it("says what a scope takes in where its label does not", async () => {
    ask("therapy.read");

    await expect.element(browserPage.getByText(/body weight and composition/)).toBeVisible();
  });

  it("ticks what was approved before and leaves the rest for the person to tick", async () => {
    ask("glucose.read therapy.read treatments.read", "glucose.read treatments.readwrite");

    await expect.element(browserPage.getByText("Previously approved")).toBeVisible();
    await expect.element(box(readings)).toBeChecked();
    await expect.element(box(treatments)).toBeChecked();
    await expect.element(box(therapy)).not.toBeChecked();
    await box(treatments).click();
    const carryOn = browserPage.getByRole("button", { name: "Continue with the ticked permissions" });
    expect((await approved(carryOn)).scope).toBe("glucose.read");
  });

  it("names what the button does while none of the newly requested scopes is ticked", async () => {
    ask("glucose.read therapy.read", "glucose.read");
    const carryOn = browserPage.getByRole("button", { name: "Continue with the ticked permissions" });
    await expect.element(carryOn).toBeEnabled();
    await expect.element(approve()).not.toBeInTheDocument();

    await box(therapy).click();
    await expect.element(approve()).toBeEnabled();
    await expect.element(carryOn).not.toBeInTheDocument();

    await box(therapy).click();
    await carryOn.click();
    await expect.poll(() => consent.mock.calls.length).toBe(1);
    expect(consent.mock.calls[0][0].scope).toBe("glucose.read");
  });

  it("grants nothing a crafted existing_scopes names beyond the boxes it shows ticked", async () => {
    ask("glucose.read therapy.read", "* therapy.readwrite alerts.read");
    await expect.element(box(therapy)).toBeChecked();
    await expect.element(box(therapy)).toBeEnabled();

    await box(therapy).click();
    const posted = await approved();

    expect(posted.scope).toBe("glucose.read");
    expect(posted.offered_scope).toBe("glucose.read therapy.read");
  });

  it("blocks approval, and says why, while nothing is ticked", async () => {
    ask("glucose.read");

    await box(readings).click();

    await expect.element(approve()).toBeDisabled();
    await expect
      .element(browserPage.getByText("Tick at least one permission to approve."))
      .toBeVisible();
    await expect.element(browserPage.getByRole("button", { name: "Deny" })).toBeEnabled();
  });

  it("shows a scope another ticked one includes as ticked, and frees it when that one is unticked", async () => {
    ask("health.read therapy.read");
    const all = box("View all health data (read-only)");
    await expect.element(box(therapy)).toBeChecked();
    await expect.element(box(therapy)).toBeDisabled();
    await expect
      .element(browserPage.getByText('Included in "View all health data (read-only)"'))
      .toBeVisible();

    await all.click();
    await box(therapy).click();

    await expect.element(box(therapy)).not.toBeChecked();
    await expect.element(approve()).toBeDisabled();
  });

  it("discloses what the ticked scopes can delete, not what was requested", async () => {
    clientInfo.answer = ({ scope }: { scope: string }) => ({
      clientId: "trio",
      displayName: "Trio",
      isKnown: true,
      deletionAccess: scope.includes("readwrite") ? "ReadWrite" : "None",
    });
    ask("glucose.read treatments.readwrite");
    const canDelete = browserPage.getByText(
      "This app can change and delete the data in the categories above."
    );
    await expect.element(canDelete).toBeVisible();

    await box("View, record and remove treatments").click();

    await expect.element(browserPage.getByText("This app cannot delete your data.")).toBeVisible();
    await expect.element(canDelete).not.toBeInTheDocument();
  });
});
