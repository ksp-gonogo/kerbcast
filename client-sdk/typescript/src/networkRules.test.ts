import { describe, expect, it } from "vitest";
import { NetworkNameMatch } from "./__generated__/types";
import type { CatalogVessel } from "./__generated__/types";
import { countRuleMatches, craftMatchesRule, nameFitsRule } from "./networkRules";

const craft = (persistentId: number, name: string, vesselType: string, relayAntenna = false): CatalogVessel => ({
  persistentId,
  name,
  vesselType,
  body: "Kerbin",
  situation: "ORBITING",
  relayAntenna,
});

const fleet = [
  craft(1, "Relay Alpha", "Relay", true),
  craft(2, "relay beta", "Probe"),
  craft(3, "KSO Comsat", "Relay", true),
  craft(4, "Relay Alpha Debris", "Debris"),
  craft(5, "Kerbal X", "Ship"),
];

describe("network rules", () => {
  it("matches name text literally and without case", () => {
    expect(nameFitsRule({ match: NetworkNameMatch.StartsWith, text: "relay" }, "Relay 1")).toBe(true);
    expect(nameFitsRule({ match: NetworkNameMatch.StartsWith, text: "Relay" }, "Old Relay")).toBe(false);
    expect(nameFitsRule({ match: NetworkNameMatch.Contains, text: "COMSAT" }, "KSO Comsat 2")).toBe(true);
    expect(nameFitsRule({ match: NetworkNameMatch.EndsWith, text: "sat" }, "Kerbsat")).toBe(true);
    expect(nameFitsRule({ match: NetworkNameMatch.StartsWith, text: "R*" }, "Relay")).toBe(false);
  });

  it("takes a craft only when every term given fits, and debris only when asked for by type", () => {
    const rule = { vesselTypes: ["Relay"], name: { match: NetworkNameMatch.StartsWith, text: "Relay" } };
    expect(fleet.filter((c) => craftMatchesRule(rule, c)).map((c) => c.persistentId)).toEqual([1]);
    expect(craftMatchesRule({}, fleet[0])).toBe(false);
    const named = { name: { match: NetworkNameMatch.StartsWith, text: "Relay Alpha" } };
    expect(fleet.filter((c) => craftMatchesRule(named, c)).map((c) => c.persistentId)).toEqual([1]);
    expect(craftMatchesRule({ vesselTypes: ["Debris"], ...named }, fleet[3])).toBe(true);
  });

  it("counts each term alone and the whole rule, leaving debris out unless asked", () => {
    const rule = { relayAntenna: true, name: { match: NetworkNameMatch.StartsWith, text: "Relay" } };
    expect(countRuleMatches(rule, fleet)).toEqual({ relayAntenna: 2, name: 2, all: 1 });
    expect(countRuleMatches({ vesselTypes: ["Debris"] }, fleet)).toEqual({ vesselTypes: 1, all: 1 });
  });
});
