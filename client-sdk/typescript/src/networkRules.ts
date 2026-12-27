/**
 * A camera network rule read the way the game reads it, so a page can say
 * which listed craft a rule would take before it is saved.
 */

import { NetworkNameMatch } from "./__generated__/types";
import type { CatalogVessel, NetworkNameRule, NetworkRule } from "./__generated__/types";

/** Whether `craftName` holds the rule's text where it asks, without regard to case. */
export function nameFitsRule(name: NetworkNameRule, craftName: string): boolean {
  const text = name.text.trim().toUpperCase();
  const craft = craftName.toUpperCase();
  switch (name.match) {
    case NetworkNameMatch.StartsWith:
      return craft.startsWith(text);
    case NetworkNameMatch.EndsWith:
      return craft.endsWith(text);
    case NetworkNameMatch.Contains:
      return craft.includes(text);
    default:
      return false;
  }
}

/* Debris is taken only when the rule's types name it, as the game does. */
function typeFits(rule: NetworkRule, craft: CatalogVessel): boolean {
  if (rule.vesselTypes === undefined) return craft.vesselType !== "Debris";
  return rule.vesselTypes.some((t) => t.toLowerCase() === craft.vesselType.toLowerCase());
}

function relayFits(rule: NetworkRule, craft: CatalogVessel): boolean {
  return rule.relayAntenna === undefined || rule.relayAntenna === (craft.relayAntenna === true);
}

function nameFits(rule: NetworkRule, craft: CatalogVessel): boolean {
  return rule.name === undefined || nameFitsRule(rule.name, craft.name);
}

/** Whether a listed craft fits every term the rule gives. A rule with no terms takes nothing, and debris only when its types name it. */
export function craftMatchesRule(rule: NetworkRule, craft: CatalogVessel): boolean {
  if (rule.vesselTypes === undefined && rule.relayAntenna === undefined && rule.name === undefined) return false;
  return typeFits(rule, craft) && relayFits(rule, craft) && nameFits(rule, craft);
}

/** How many craft each term takes on its own, absent for a term the rule does not give, and how many the whole rule takes. */
export interface NetworkRuleCounts {
  vesselTypes?: number;
  relayAntenna?: number;
  name?: number;
  all: number;
}

/**
 * Counts `craft` against each of the rule's terms and against the whole
 * rule. Debris is left out unless the rule's types name it, as the game
 * leaves it out of the rule's members.
 */
export function countRuleMatches(rule: NetworkRule, craft: ReadonlyArray<CatalogVessel>): NetworkRuleCounts {
  const debrisAsked = rule.vesselTypes?.some((t) => t.toLowerCase() === "debris") === true;
  const pool = debrisAsked ? craft : craft.filter((c) => c.vesselType !== "Debris");
  const count = (fits: (c: CatalogVessel) => boolean) => pool.filter(fits).length;
  return {
    ...(rule.vesselTypes !== undefined ? { vesselTypes: count((c) => typeFits(rule, c)) } : {}),
    ...(rule.relayAntenna !== undefined ? { relayAntenna: count((c) => relayFits(rule, c)) } : {}),
    ...(rule.name !== undefined ? { name: count((c) => nameFits(rule, c)) } : {}),
    all: count((c) => craftMatchesRule(rule, c)),
  };
}
