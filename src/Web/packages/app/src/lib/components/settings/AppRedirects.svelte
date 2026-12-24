<script lang="ts">
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import CopyButton from "#lib/components/members/CopyButton.svelte";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import {
    getOAuthRedirects,
    setOAuthRedirects,
  } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";

  const canManageSettings = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "tenant.settings")
  );
  // The demo's account holds tenant.settings, but the endpoint refuses it (DenyDemoSubject).
  const canChange = $derived(page.data.refusedAsDemoSubject !== true);

  const rulesQuery = $derived(canManageSettings ? getOAuthRedirects() : null);
  retainQuery(() => rulesQuery);
  const rules = $derived(rulesQuery?.current);
  const mcpAddress = $derived(`${page.url.origin}/mcp`);

  let busy = $state(false);
  let errorMessage = $state<string | null>(null);
  let address = $state("");

  interface Change {
    preset?: { id: string; on: boolean };
    allowLoopback?: boolean;
    addresses?: string[];
    allApps?: boolean;
  }

  /** Saves the whole rule set with one part changed; false when the server refused it. */
  async function save(change: Change): Promise<boolean> {
    if (!rules) return false;
    busy = true;
    errorMessage = null;
    const { preset } = change;
    try {
      await setOAuthRedirects({
        presets: (rules.presets ?? [])
          .filter((p) => (p.id === preset?.id ? preset?.on : p.enabled))
          .map((p) => p.id ?? ""),
        allowLoopback: change.allowLoopback ?? rules.allowLoopback ?? false,
        addresses: change.addresses ?? rules.addresses ?? [],
        allApps: change.allApps ?? rules.allApps ?? false,
      });
      return true;
    } catch (err) {
      errorMessage = describeSubmitError(
        err,
        "Could not save the app connection settings. Try again."
      );
      return false;
    } finally {
      busy = false;
    }
  }

  async function add() {
    const entry = address.trim();
    if (!entry || busy) return;
    if (await save({ addresses: [...(rules?.addresses ?? []), entry] })) {
      address = "";
    }
  }
</script>

{#if canManageSettings}
  <Card.Root>
    <Card.Header>
      <Card.Title>App connections</Card.Title>
      <Card.Description>
        When an app asks for access to this site, Nocturne sends the answer to an address that the
        app names. Anyone can register an app under any name, so every app that returns to a web
        address must be allowed here. A change applies to new sign-ins. Apps that are already
        connected stay connected until you revoke them under Connectors & apps.
      </Card.Description>
    </Card.Header>
    <Card.Content class="space-y-5">
      {#if rulesQuery?.error}
        <Alert.Root variant="destructive">
          <AlertTriangle class="h-4 w-4" />
          <Alert.Title>Could not load the app connection settings</Alert.Title>
          <Alert.Description>
            {remoteErrorMessage(rulesQuery.error, "Reload the page to try again.")}
          </Alert.Description>
        </Alert.Root>
      {:else if !rules}
        <div class="flex items-center justify-center py-6">
          <Loader2 class="h-6 w-6 animate-spin text-muted-foreground" />
        </div>
      {:else}
        {#if !canChange}
          <p class="text-sm text-muted-foreground">
            You cannot change these settings on the demo site.
          </p>
        {/if}

        <div class="flex items-start justify-between gap-4">
          <div class="min-w-0">
            <h3 class="font-medium">Assistant (MCP) address</h3>
            <p class="max-w-prose text-sm text-muted-foreground">
              Enter this address in an AI assistant to connect it.
            </p>
            <p class="break-all font-mono text-sm">{mcpAddress}</p>
          </div>
          <CopyButton text={mcpAddress} label="Copy the assistant address" class="shrink-0" />
        </div>

        {#each rules.presets ?? [] as preset (preset.id)}
          <div class="flex items-start justify-between gap-4">
            <div class="min-w-0">
              <h3 class="font-medium">{preset.name}</h3>
              <p class="break-all text-sm text-muted-foreground">{preset.address}</p>
            </div>
            <Switch
              checked={preset.enabled ?? false}
              disabled={busy || !canChange}
              onCheckedChange={(on: boolean) => save({ preset: { id: preset.id ?? "", on } })}
              aria-label={preset.name}
            />
          </div>
        {/each}

        <div class="flex items-start justify-between gap-4">
          <div class="min-w-0">
            <h3 class="font-medium">Apps on your computer</h3>
            <p class="max-w-prose text-sm text-muted-foreground">
              Lets an app that runs on the computer of the person who signs in use the assistant
              address, for example Claude Code. Any program on that computer could receive the
              access.
            </p>
          </div>
          <Switch
            checked={rules.allowLoopback ?? false}
            disabled={busy || !canChange}
            onCheckedChange={(on: boolean) => save({ allowLoopback: on })}
            aria-label="Apps on your computer"
          />
        </div>

        <div class="space-y-3">
          <div>
            <h3 class="font-medium">Other allowed addresses</h3>
            <p class="max-w-prose text-sm text-muted-foreground">
              Add the redirect address of each other app that you trust. You can add up to 20, one
              at a time. An address must start with https:// and match exactly.
            </p>
          </div>
          {#if (rules.addresses ?? []).length > 0}
            <ul class="divide-y divide-border rounded-md border border-border">
              {#each rules.addresses ?? [] as entry (entry)}
                <li class="flex items-center justify-between gap-3 px-3 py-2">
                  <span class="min-w-0 break-all text-sm">{entry}</span>
                  <Button
                    type="button"
                    variant="ghost-destructive"
                    size="sm"
                    class="shrink-0"
                    aria-label={`Remove ${entry}`}
                    disabled={busy || !canChange}
                    onclick={() =>
                      save({
                        addresses: (rules.addresses ?? []).filter((a) => a !== entry),
                      })}
                  >
                    <Trash2 class="h-3.5 w-3.5" />
                  </Button>
                </li>
              {/each}
            </ul>
          {/if}
          <form
            class="flex flex-col gap-3 @md:flex-row @md:items-end"
            onsubmit={(e) => {
              e.preventDefault();
              void add();
            }}
          >
            <div class="flex-1 space-y-2">
              <Label for="allowed-redirect-address">Redirect address</Label>
              <Input
                id="allowed-redirect-address"
                type="text"
                inputmode="url"
                autocomplete="off"
                spellcheck="false"
                bind:value={address}
                disabled={!canChange}
              />
            </div>
            <Button type="submit" disabled={busy || !canChange || !address.trim()}>
              Add address
            </Button>
          </form>
        </div>

        <div class="flex items-start justify-between gap-4 border-t border-border pt-5">
          <div class="min-w-0">
            <h3 class="font-medium">Check all apps</h3>
            <p class="max-w-prose text-sm text-muted-foreground">
              Checks apps that ask for ordinary access, not only those that use the assistant
              address. If you turn this off, any web app that someone registers can ask a member for
              access, including access to change data, and gets it if the member approves. This
              switch does not cover apps installed on a phone or a computer, or sign-in with a code.
            </p>
          </div>
          <Switch
            checked={rules.allApps ?? false}
            disabled={busy || !canChange}
            onCheckedChange={(on: boolean) => save({ allApps: on })}
            aria-label="Check all apps"
          />
        </div>

        {#if errorMessage}
          <p class="text-sm text-destructive" role="alert">{errorMessage}</p>
        {/if}
      {/if}
    </Card.Content>
  </Card.Root>
{/if}
