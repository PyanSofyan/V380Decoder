"""Fail closed on version reuse, mismatched Git tags and GitHub API errors."""

import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path


VERSION = re.compile(r"v[0-9]+\.[0-9]+\.[0-9]+(?:[.-][A-Za-z0-9.-]+)?")
SHA = re.compile(r"[0-9a-f]{40}")


class ReleaseError(RuntimeError):
    pass


def valid_tag(tag):
    return bool(VERSION.fullmatch(tag) and ".." not in tag and not tag.endswith("."))


def release_tag(event, ref, requested):
    if event == "pull_request":
        return ""
    if event == "workflow_dispatch":
        tag = requested
        if ref not in ("refs/heads/main", f"refs/tags/{tag}"):
            raise ReleaseError("Dispatch releases only from main or the matching release tag")
    elif event == "push" and ref.startswith("refs/tags/"):
        tag = ref.removeprefix("refs/tags/")
    else:
        raise ReleaseError("Unexpected release event or ref")
    if not valid_tag(tag):
        raise ReleaseError("Invalid release version")
    return tag


class GitHub:
    def __init__(self, base, repository, token):
        if not base.startswith("https://") or not re.fullmatch(r"[\w.-]+/[\w.-]+", repository):
            raise ReleaseError("Invalid GitHub API context")
        if not token:
            raise ReleaseError("Missing GitHub API token")
        self.base = base.rstrip("/") + "/repos/" + repository
        self.token = token

    def request(self, path, *, data=None, missing_ok=False):
        req = urllib.request.Request(
            self.base + path, data=None if data is None else json.dumps(data).encode(),
            headers={
                "Accept": "application/vnd.github+json",
                "Authorization": "Bearer " + self.token,
                "Content-Type": "application/json",
                "X-GitHub-Api-Version": "2022-11-28",
            },
            method="GET" if data is None else "POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=30) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            if error.code == 404 and missing_ok and data is None:
                return None
            raise ReleaseError(f"GitHub API {req.method} {path}: HTTP {error.code}") from error

    def tag_commit(self, tag):
        encoded = urllib.parse.quote(tag, safe="")
        result = self.request("/git/ref/tags/" + encoded, missing_ok=True)
        if result is None:
            return None
        if result["ref"] != "refs/tags/" + tag:
            raise ReleaseError("GitHub returned an unexpected ref")
        obj = result["object"]
        visited = set()
        # Peel lightweight, annotated and nested annotated tags; never accept trees/blobs.
        while obj["type"] == "tag":
            sha = obj["sha"]
            if not SHA.fullmatch(sha) or sha in visited or len(visited) >= 16:
                raise ReleaseError("Invalid or cyclic annotated tag")
            visited.add(sha)
            obj = self.request("/git/tags/" + sha)["object"]
        if obj["type"] != "commit" or not SHA.fullmatch(obj["sha"]):
            raise ReleaseError("Release tag does not resolve to a commit")
        return obj["sha"]

    def reject_existing_release(self, tag):
        # The list endpoint includes drafts for callers with sufficient access.
        # Paginate; a failed/unauthorized listing is not evidence that a release is absent.
        page = 1
        while True:
            releases = self.request(f"/releases?per_page=100&page={page}")
            if not isinstance(releases, list):
                raise ReleaseError("Unexpected release listing")
            if any(item["tag_name"] == tag for item in releases):
                raise ReleaseError(f"Release {tag} already exists (possibly a draft); refusing to overwrite")
            if len(releases) < 100:
                return
            page += 1

    def create_tag(self, tag, sha):
        # POST is create-only: a competing creator fails the request, never moves a ref.
        self.request("/git/refs", data={"ref": "refs/tags/" + tag, "sha": sha})


def check_release(api, tag, sha, *, may_create=False, reserve=False):
    if not valid_tag(tag) or not SHA.fullmatch(sha):
        raise ReleaseError("Invalid release tag or commit")
    api.reject_existing_release(tag)
    actual = api.tag_commit(tag)
    if actual is None:
        if not may_create:
            raise ReleaseError(f"Release tag {tag} does not exist")
        if not reserve:
            return
        api.create_tag(tag, sha)
        actual = api.tag_commit(tag)
    if actual != sha:
        raise ReleaseError(f"Tag {tag} points to {actual}, not build commit {sha}")
    # Re-check when reserving, including drafts now visible to the write token.
    if reserve:
        api.reject_existing_release(tag)


def run():
    event = os.environ["GITHUB_EVENT_NAME"]
    ref = os.environ["GITHUB_REF"]
    sha = os.environ["GITHUB_SHA"]
    checkout = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    if not SHA.fullmatch(sha) or checkout != sha:
        raise ReleaseError("Checked-out commit differs from workflow commit")
    tag = release_tag(event, ref, os.environ.get("REQUESTED_VERSION", ""))
    mode = sys.argv[1]
    if mode not in ("preflight", "reserve", "check"):
        raise ReleaseError("Unknown guard mode")
    if tag:
        api = GitHub(os.environ["GITHUB_API_URL"], os.environ["GITHUB_REPOSITORY"], os.environ["GH_TOKEN"])
        # A manual main dispatch may create a new tag, but only in the final write job.
        may_create = event == "workflow_dispatch" and ref == "refs/heads/main" and mode != "check"
        check_release(api, tag, sha, may_create=may_create, reserve=mode == "reserve")
    elif mode != "preflight":
        raise ReleaseError("Pull requests cannot publish releases")
    if mode == "preflight":
        with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
            output.write(f"tag={tag}\nsha={sha}\n")
    print(f"Release guard ({mode}): {tag or 'PR build'}, source {sha}")


if __name__ == "__main__":
    try:
        run()
    except (ReleaseError, KeyError, ValueError, OSError, subprocess.SubprocessError) as error:
        sys.exit(f"Release guard: {error}")
