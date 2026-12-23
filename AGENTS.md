# Agent instructions

## DO NOT WRITE TO UPSTREAM

This repository is a **fork**: `fetwar/sendspin-windows` (remote `origin`).
The upstream is `Sendspin/sendspin-windows`. The SDK upstream is `Sendspin/sendspin-dotnet`.

**Never write to either upstream without explicit authorisation from the user in the current conversation.**
That covers pull requests, issues, issue or PR comments, reviews, reactions, labels, releases, branches,
tags and pushes. Reading upstream (issues, PRs, code, releases) is fine.

Authorisation is per action. An earlier "yes" does not carry over to the next write.

### Why this needs care: `gh` targets the upstream by default

In a fork, the GitHub CLI and API resolve to the **parent** repository unless told otherwise.
A plain `gh pr create` here opens a pull request against `Sendspin/sendspin-windows`.

Rules for every command that writes:

- Always pass the repository explicitly: `gh pr create --repo fetwar/sendspin-windows --base master --head <branch>`.
  The same goes for `gh issue create`, `gh issue comment`, `gh pr comment`, `gh pr review`, `gh release create`
  and `gh workflow run`: each takes `--repo fetwar/sendspin-windows`.
- For `gh api`, write the full path, `repos/fetwar/sendspin-windows/...`. Never use the `{owner}/{repo}`
  placeholders for a write, and never send `POST`, `PATCH`, `PUT` or `DELETE` to a `repos/Sendspin/...` path.
- Before any write, print the target and check it: `gh repo set-default --view` must show
  `fetwar/sendspin-windows`. If it shows nothing or the upstream, stop and fix it with
  `gh repo set-default fetwar/sendspin-windows`.
- Do not add a git remote that points at an upstream with a push URL. If an upstream remote is needed for
  fetching, disable pushing on it: `git remote set-url --push upstream DISABLED`.
- Push only to `origin`, and name it: `git push origin <branch>`.
- Do not write `#63`-style references or `Sendspin/sendspin-windows#63` in commit messages, PR bodies or
  comments on the fork unless the user asks. GitHub posts a cross-reference on the upstream issue.
  The same applies to `@mentions` of upstream maintainers.

When the user does authorise an upstream pull request, show them the exact command, title and body first.

## Project documentation

Architecture, build and conventions are in [`claude.md`](claude.md) and [`CONTRIBUTING.md`](CONTRIBUTING.md).
