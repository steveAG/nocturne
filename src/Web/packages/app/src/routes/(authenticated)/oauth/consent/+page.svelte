<script lang="ts">
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Shield from "@lucide/svelte/icons/shield";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Check from "@lucide/svelte/icons/check";
  import ShieldPlus from "@lucide/svelte/icons/shield-plus";
  import Clock from "@lucide/svelte/icons/clock";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Globe from "@lucide/svelte/icons/globe";
  import { consentForm, getClientInfo } from "../oauth.remote";
  import { FormError, useSubmission } from "#lib/forms/index.js";
  import { approvalIncludes } from "#lib/authorization/scopes.js";
  import { getOAuthScopeDescription } from "#lib/constants/oauth-scopes.js";
  import { scopeCategories } from "#lib/constants/scope-labels.svelte.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import DeletionDisclosure from "#lib/components/auth/DeletionDisclosure.svelte";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";

  // Parse OAuth parameters from URL
  const clientId = $derived(page.url.searchParams.get("client_id") ?? "");
  const redirectUri = $derived(page.url.searchParams.get("redirect_uri") ?? "");
  const scope = $derived(page.url.searchParams.get("scope") ?? "");
  const oauthState = $derived(page.url.searchParams.get("state") ?? "");
  const codeChallenge = $derived(page.url.searchParams.get("code_challenge") ?? "");
  const existingScopes = $derived(page.url.searchParams.get("existing_scopes") ?? "");
  /** The RFC 8707 resource the authorize request named; it goes back with the decision. */
  const resource = $derived(page.url.searchParams.get("resource") ?? "");
  /** An assistant connects through the MCP endpoint, whose resource path is `/mcp`. */
  const forAssistant = $derived.by(() => {
    try {
      return new URL(resource).pathname.replace(/\/+$/, "") === "/mcp";
    } catch {
      return false;
    }
  });

  const missingParams = $derived(!clientId || !redirectUri || !scope || !codeChallenge);

  // Fetch client info via remote function
  const clientInfoQuery = $derived(clientId ? getClientInfo({ clientId, scope }) : null);
  retainQuery(() => clientInfoQuery);
  const clientInfo = $derived(
    clientInfoQuery?.current ?? {
      clientId,
      displayName: null,
      isKnown: false,
      homepage: null,
      logoUri: null,
      deletionAccess: undefined,
    }
  );

  const scopes = $derived([...new Set(scope.split(" ").filter(Boolean))]);
  const appName = $derived(clientInfo.displayName ?? clientId);

  /**
   * Previously-approved scopes parsed from the query parameter. Anyone can write that parameter, so
   * it decides only the grouping and which boxes start ticked.
   */
  const existing = $derived(existingScopes.split(" ").filter(Boolean));
  const hasExistingScopes = $derived(existing.length > 0);

  /** Scopes that are newly requested (not previously approved). */
  const newScopes = $derived(scopes.filter((s) => !approvalIncludes(existing, s)));

  /** Scopes that were previously approved. */
  const previouslyApprovedScopes = $derived(scopes.filter((s) => approvalIncludes(existing, s)));

  /** Whether this is a scope upgrade (has both new and existing scopes). */
  const isScopeUpgrade = $derived(hasExistingScopes && newScopes.length > 0);

  /** The boxes the person has changed. */
  let choices = $state<Record<string, boolean>>({});

  /**
   * A box the person has not changed starts ticked on a first consent. When the app already has a
   * grant, only what that grant covers does, so approving again does not undo an earlier refusal.
   */
  const chosen = (s: string) => choices[s] ?? (!hasExistingScopes || approvalIncludes(existing, s));

  /** Another chosen scope that gives `s` whatever its own box says. */
  const includedIn = (s: string) =>
    scopes.find((other) => other !== s && chosen(other) && approvalIncludes([other], s));

  const ticked = (s: string) => chosen(s) || includedIn(s) !== undefined;

  const approvedScope = $derived(scopes.filter(ticked).join(" "));

  /** Whether approving would leave the app with none of what it newly asks for. */
  const addsNothing = $derived(isScopeUpgrade && !newScopes.some(ticked));

  /** What the ticked scopes can delete, which can be less than what the app asked for. */
  const deletionQuery = $derived(
    clientId && approvedScope ? getClientInfo({ clientId, scope: approvedScope }) : null
  );
  retainQuery(() => deletionQuery);
  const deletionAccess = $derived(deletionQuery?.current?.deletionAccess);

  /** What a scope takes in, where its label does not say. */
  function scopeDetail(s: string): string | undefined {
    const category = scopeCategories().find((c) =>
      [c.read, c.readwrite, c.full].some((x) => x === s)
    );
    return category && category.description !== getOAuthScopeDescription(s)
      ? category.description
      : undefined;
  }

  /** State for the "limit to 24 hours" checkbox */
  let limitTo24Hours = $state(false);

  // Get form-level issues for error display
  const formIssues = $derived(consentForm.fields.allIssues() ?? []);

  // A SvelteKit remote form can only be bound to a single <form> element, so Deny
  // and Approve each need their own keyed instance of the same remote function.
  const denyForm = $derived(consentForm.for("deny"));
  const approveForm = $derived(consentForm.for("approve"));
  const submission = useSubmission();
</script>

<svelte:head>
  <title>Authorize {appName} - Nocturne</title>
</svelte:head>

{#snippet permission(s: string)}
  {@const parent = includedIn(s)}
  {@const detail = scopeDetail(s)}
  <li class="flex items-start gap-3 text-sm">
    <Checkbox
      id="scope-{s}"
      class="mt-0.5"
      checked={ticked(s)}
      disabled={parent !== undefined}
      onCheckedChange={(value) => (choices[s] = value === true)}
      aria-describedby={detail ? `scope-${s}-detail` : undefined}
    />
    <div class="space-y-1">
      <Label for="scope-{s}" variant="option">
        {getOAuthScopeDescription(s)}
      </Label>
      {#if detail}
        <p id="scope-{s}-detail" class="text-xs text-muted-foreground">{detail}</p>
      {/if}
      {#if parent}
        <p class="text-xs text-muted-foreground">
          Included in "{getOAuthScopeDescription(parent)}"
        </p>
      {/if}
    </div>
  </li>
{/snippet}

<div class="flex min-h-screen items-center justify-center bg-background p-4">
  {#if missingParams || clientInfoQuery?.error || deletionQuery?.error}
    <Card.Root class="w-full max-w-md">
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
        >
          <AlertTriangle class="h-6 w-6 text-destructive" />
        </div>
        <Card.Title class="text-2xl font-bold">Invalid request</Card.Title>
        <Card.Description>
          {#if missingParams}
            Missing required OAuth parameters.
          {:else}
            Could not load the details of this app.
          {/if}
        </Card.Description>
      </Card.Header>
    </Card.Root>
  {:else}
    <Card.Root class="w-full max-w-md" data-testid="oauth-consent-card">
      <Card.Header class="space-y-1 text-center">
        {#if clientInfo.logoUri}
          <div
            class="mx-auto mb-4 flex h-14 w-14 items-center justify-center rounded-2xl bg-muted/50 border"
          >
            <img src={clientInfo.logoUri} alt="" class="h-10 w-10" draggable="false" />
          </div>
        {:else}
          <div
            class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10"
          >
            <Shield class="h-6 w-6 text-primary" />
          </div>
        {/if}
        <Card.Title class="text-2xl font-bold">
          {isScopeUpgrade ? "Additional permissions" : "Authorize application"}
        </Card.Title>
        <Card.Description>
          {#if isScopeUpgrade}
            <span class="font-semibold text-foreground">{appName}</span>
            is requesting additional access to your Nocturne data.
          {:else}
            <span class="font-semibold text-foreground">{appName}</span>
            wants to access your Nocturne data.
          {/if}
        </Card.Description>
      </Card.Header>

      <Card.Content class="space-y-4">
        {#if !clientInfo.isKnown}
          <div class="flex items-start gap-3 rounded-md border border-warning/30 bg-warning/10 p-3">
            <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0 text-warning" />
            <p class="text-sm text-warning">
              This application is not in the Nocturne known app directory. Only approve if you trust
              this application.
            </p>
          </div>
        {:else if clientInfo.homepage}
          <div class="flex items-center justify-center gap-2 text-sm text-muted-foreground">
            <a
              href={clientInfo.homepage}
              target="_blank"
              rel="external noopener noreferrer"
              class="inline-flex items-center gap-1 hover:text-foreground"
            >
              {clientInfo.homepage}
              <ExternalLink class="h-3 w-3" />
            </a>
          </div>
        {/if}

        <div class="flex items-start gap-3 rounded-md bg-muted/50 p-3">
          <Globe class="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
          <p class="text-sm text-muted-foreground">
            Approving sends access to
            <span class="break-all font-mono text-foreground">{redirectUri}</span>
          </p>
        </div>

        {#if forAssistant}
          <div class="flex items-start gap-3 rounded-md bg-muted/50 p-3">
            <Globe class="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
            <p class="text-sm text-muted-foreground">
              This assistant sends the data it receives to its provider.
            </p>
          </div>
        {/if}

        <Separator />

        {#if isScopeUpgrade}
          <!-- Scope upgrade: show new and existing scopes separately -->

          <!-- New permissions section -->
          <div>
            <div class="mb-3 flex items-center gap-2">
              <ShieldPlus class="h-4 w-4 text-warning" />
              <p class="text-sm font-medium text-foreground">New permissions requested</p>
            </div>
            <div class="rounded-md border border-warning/30 bg-warning/10 p-3">
              <ul class="space-y-3">
                {#each newScopes as s (s)}
                  {@render permission(s)}
                {/each}
              </ul>
            </div>
          </div>

          <!-- Previously approved section -->
          {#if previouslyApprovedScopes.length > 0}
            <div>
              <div class="mb-3 flex items-center gap-2">
                <Check class="h-4 w-4 text-muted-foreground" />
                <p class="text-sm font-medium text-muted-foreground">Previously approved</p>
              </div>
              <ul class="space-y-3">
                {#each previouslyApprovedScopes as s (s)}
                  {@render permission(s)}
                {/each}
              </ul>
            </div>
          {/if}
        {:else}
          <!-- First-time auth or no existing scopes: single list -->
          <div>
            <p class="mb-3 text-sm font-medium text-foreground">
              This application is requesting permission to:
            </p>
            <ul class="space-y-3">
              {#each scopes as s (s)}
                {@render permission(s)}
              {/each}
            </ul>
          </div>
        {/if}

        <DeletionDisclosure access={deletionAccess} />

        <Separator />

        <!-- Data access restriction option -->
        <div class="flex items-start gap-3 rounded-md border bg-muted/30 p-3">
          <Clock class="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
          <div class="flex-1 space-y-1">
            <div class="flex items-center gap-2">
              <Checkbox
                id="limit-24-hours"
                bind:checked={limitTo24Hours}
                aria-describedby="limit-24-hours-description"
              />
              <Label for="limit-24-hours" class="cursor-pointer">
                Only share data from the last 24 hours
              </Label>
            </div>
            <p id="limit-24-hours-description" class="text-xs text-muted-foreground">
              When enabled, this app will only be able to access data from the last 24 hours.
              Historical reports will show a notice that data is limited.
            </p>
          </div>
        </div>

        <Separator />

        {#each formIssues as issue, i (i)}
          <div
            class="flex items-start gap-3 rounded-md border border-destructive/20 bg-destructive/5 p-3"
          >
            <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0 text-destructive" />
            <p class="text-sm text-destructive">{issue.message}</p>
          </div>
        {/each}

        <FormError issues={submission.error} />

        {#if !approvedScope}
          <p class="text-sm text-muted-foreground">Tick at least one permission to approve.</p>
        {/if}

        {#if isHandedOffSession()}
          <SignInGate reason="Sign in again to approve or deny this app." />
        {:else}
          <div class="flex gap-3">
            <form
              {...denyForm.enhance(async ({ submit }) => {
                await submission.run(submit);
              })}
              class="flex-1"
            >
              <input {...denyForm.fields.client_id.as("hidden", clientId)} />
              <input {...denyForm.fields.redirect_uri.as("hidden", redirectUri)} />
              <input {...denyForm.fields.scope.as("hidden", scope)} />
              <input {...denyForm.fields.state.as("hidden", oauthState)} />
              <input {...denyForm.fields.code_challenge.as("hidden", codeChallenge)} />
              <input {...denyForm.fields.resource.as("hidden", resource)} />
              <input {...denyForm.fields.approved.as("hidden", "false")} />
              <input
                {...denyForm.fields.limit_to_24_hours.as(
                  "hidden",
                  limitTo24Hours ? "true" : "false"
                )}
              />
              <Button type="submit" variant="outline" class="w-full" disabled={!!denyForm.pending}>
                {#if denyForm.pending}
                  <Loader2 class="mr-2 h-4 w-4 animate-spin" />
                {/if}
                Deny
              </Button>
            </form>
            <form
              {...approveForm.enhance(async ({ submit }) => {
                await submission.run(submit);
              })}
              class="flex-1"
            >
              <input {...approveForm.fields.client_id.as("hidden", clientId)} />
              <input {...approveForm.fields.redirect_uri.as("hidden", redirectUri)} />
              <input {...approveForm.fields.scope.as("hidden", approvedScope)} />
              <input {...approveForm.fields.offered_scope.as("hidden", scopes.join(" "))} />
              <input {...approveForm.fields.state.as("hidden", oauthState)} />
              <input {...approveForm.fields.code_challenge.as("hidden", codeChallenge)} />
              <input {...approveForm.fields.resource.as("hidden", resource)} />
              <input {...approveForm.fields.approved.as("hidden", "true")} />
              <input
                {...approveForm.fields.limit_to_24_hours.as(
                  "hidden",
                  limitTo24Hours ? "true" : "false"
                )}
              />
              <Button
                type="submit"
                class="h-auto min-h-9 w-full whitespace-normal"
                disabled={!!approveForm.pending || deletionAccess == null}
              >
                {#if approveForm.pending}
                  <Loader2 class="mr-2 h-4 w-4 animate-spin" />
                {/if}
                {#if addsNothing}
                  Continue without the new permissions
                {:else}
                  Approve
                {/if}
              </Button>
            </form>
          </div>
        {/if}
      </Card.Content>
    </Card.Root>
  {/if}
</div>
