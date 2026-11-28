import { describe, it, expect } from "vitest";
import { GITHUB_URL, UPSTREAM_GITHUB_URL, pullRequestUrl } from "./appInfo";

describe("appInfo links", () => {
  // This build is the Filcronet fork: the About box's source link must point at the code that is actually
  // running (AGPL), which is the fork, not the project it was forked from.
  it("points the source link at the fork", () => {
    expect(GITHUB_URL).toBe("https://github.com/marcocrotti69/Diariz");
    expect(UPSTREAM_GITHUB_URL).toBe("https://github.com/kenhayward/Diariz");
  });

  // Releases made before the fork were merged upstream and keep their upstream PR numbers; the fork's own
  // releases are numbered by the fork's PRs, which start again from 1.
  it("links an upstream release to the upstream PR", () => {
    expect(pullRequestUrl({ pr: 880 })).toBe("https://github.com/kenhayward/Diariz/pull/880");
  });

  it("links a fork release to the fork's PR", () => {
    expect(pullRequestUrl({ pr: 2, fork: true })).toBe("https://github.com/marcocrotti69/Diariz/pull/2");
  });

  it("has no link for a release without a PR", () => {
    expect(pullRequestUrl({})).toBeNull();
  });
});
