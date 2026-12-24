# .agent

Agent skills and prompts for this repository, kept in-repo so both local Claude Code sessions and
GitHub Actions use the same instructions.

| Skill | Purpose |
|-------|---------|
| [skills/review-pr](skills/review-pr/SKILL.md) | Repo-specific PR / branch code review: convention checklist plus a defect hunt for silent rendering bugs |

## Run locally

From the repo root in Claude Code:

```
Follow .agent/skills/review-pr/SKILL.md and review PR 123
Follow .agent/skills/review-pr/SKILL.md and review my current branch against develop
```

Or non-interactively:

```
claude -p "Follow .agent/skills/review-pr/SKILL.md and review the current branch against develop"
```

## Run on GitHub

`.github/workflows/claude-review.yml` runs the same skill. It is manual-only (no automatic runs),
so it never spends tokens unless asked:

- Actions tab → **Claude PR Review** → **Run workflow** → enter the PR number, or
  `gh workflow run claude-review.yml -f pr_number=123`
- Comment `@claude review` on a same-repo PR (users with write access only; the PR code is checked out separately as untrusted input, and
  the review skill always comes from the default branch)
