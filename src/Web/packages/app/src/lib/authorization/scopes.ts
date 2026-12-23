/**
 * Scope checks against the viewer's granted scopes (`page.data.effectivePermissions`, the API's
 * `GET /api/v4/me/permissions`).
 *
 * A mirror of the server's `Scope.Satisfies`, which is the predicate `RequireScopeAttribute`
 * evaluates: full access satisfies everything, an atom satisfies itself, a readwrite atom satisfies
 * its read counterpart, `audit.manage` satisfies `audit.read`, and `tenant.settings` satisfies both
 * connector atoms. A check here only decides what to offer; the endpoint still answers on the
 * server's own terms.
 */

const FULL_ACCESS = "*";

/**
 * Implications beyond the readwrite-to-read rule: for a required scope, the granted scopes that
 * satisfy it without matching it. Mirrors the entries the server's `Scope.SatisfiedBy` carries
 * beyond the readwrite pairs.
 */
const EXTRA_IMPLICATIONS: Readonly<Record<string, readonly string[]>> = {
  "audit.read": ["audit.manage"],
  "alerts.acknowledge": ["alerts.readwrite"],
  "connectors.read": ["tenant.settings"],
  "connectors.readwrite": ["tenant.settings"],
};

/** Whether `granted` covers `required`. */
export function satisfiesScope(granted: readonly string[], required: string): boolean {
  if (granted.includes(FULL_ACCESS) || granted.includes(required)) return true;
  if (
    required.endsWith(".read") &&
    granted.includes(`${required.slice(0, -".read".length)}.readwrite`)
  )
    return true;
  return EXTRA_IMPLICATIONS[required]?.some((scope) => granted.includes(scope)) ?? false;
}

/**
 * The data categories the `health` aliases stand for, as the server's `Scope.Normalize` expands
 * them.
 */
const HEALTH_CATEGORIES = [
  "glucose",
  "treatments",
  "devices",
  "therapy",
  "heartrate",
  "stepcount",
  "sleep",
  "food",
];

function expandAlias(scope: string): string[] {
  if (scope !== "health.read" && scope !== "health.readwrite") return [scope];
  const level = scope.slice("health.".length);
  return HEALTH_CATEGORIES.map((category) => `${category}.${level}`);
}

/**
 * Whether approving `approved` also gives `scope`, either side possibly an alias. For a consent
 * screen, which lists what a client asked for before the server has expanded it.
 */
export function approvalIncludes(approved: readonly string[], scope: string): boolean {
  const granted = approved.flatMap(expandAlias);
  return expandAlias(scope).every((atom) => satisfiesScope(granted, atom));
}

/** Whether `granted` covers every scope in `required`. */
export function satisfiesAllScopes(
  granted: readonly string[],
  required: readonly string[]
): boolean {
  return required.every((scope) => satisfiesScope(granted, scope));
}
