"""Resolve only commits from the checked-out repository's own branch history."""
import os
from pathlib import Path
import re
import subprocess


def git(root, *args):
    return subprocess.run(["git", "-C", str(root), *args], text=True, capture_output=True, check=True).stdout.strip()


def resolve(root, requested, protected):
    # Resolve branch names in the remote namespace, never through local aliases,
    # pull-request refs, arbitrary revspecs, or another fetch supplied by a caller.
    if re.fullmatch("[0-9a-f]{40}", requested):
        revision = requested
    else:
        if not re.fullmatch(r"[a-zA-Z0-9_][a-zA-Z0-9_./-]{0,254}", requested):
            raise ValueError("Expected a branch, a tag or an exact commit ID")
        if requested.startswith("refs/tags/"):
            names = [requested]
        elif requested.startswith("refs/heads/"):
            names = ["refs/remotes/origin/" + requested.removeprefix("refs/heads/")]
        elif requested.startswith("refs/"):
            raise ValueError("Unsupported validation ref")
        else:
            names = ["refs/remotes/origin/" + requested, "refs/tags/" + requested]
        for name in names:
            git(root, "check-ref-format", name)
        known = set(git(root, "for-each-ref", "--format=%(refname)", *names).splitlines())
        matches = known.intersection(names)
        if len(matches) != 1:
            raise ValueError("Select an unambiguous repository branch or release tag")
        revision = git(root, "rev-parse", "--verify", matches.pop() + "^{commit}")
    if not re.fullmatch("[0-9a-f]{40}", revision):
        raise ValueError("Expected a commit ID")
    # Default-branch, tag and protected-ref runs can populate caches used by
    # releases. Only accept commits reachable from reviewed main in that case.
    containing = git(root, "for-each-ref", "--format=%(refname)", "--contains=" + revision,
                     "refs/remotes/origin/").splitlines()
    if not containing or (protected and "refs/remotes/origin/main" not in containing):
        raise ValueError("Source is outside authorized history. Dispatch candidate tests from a candidate branch.")
    return revision


def main():
    protected = (os.environ["GITHUB_REF"] == "refs/heads/main" or
                 not os.environ["GITHUB_REF"].startswith("refs/heads/") or
                 os.environ.get("GITHUB_REF_PROTECTED", "true") != "false")
    root = Path.cwd()
    release = os.environ["SUITE"] in ("release-images", "upgrade-local", "upgrade-oidc")
    requested = "refs/tags/" + os.environ["RELEASE_TAG"] if release else os.environ["SOURCE_REF"]
    targets = [(root, resolve(root, requested, protected or release))]
    if os.environ["SUITE"] == "pairing":
        peer = root / "work/rateldesk"
        targets.append((peer, resolve(peer, os.environ["RATELDESK_PAIRING_REF"], protected)))
    for path, revision in reversed(targets):
        git(path, "checkout", "--detach", revision)
        if git(path, "rev-parse", "HEAD") != revision:
            raise ValueError("Validation checkout mismatch")
        print(f"Verified {path.name} source {revision}")


if __name__ == "__main__":
    main()
