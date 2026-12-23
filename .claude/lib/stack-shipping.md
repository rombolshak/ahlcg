# Submit one reviewed layer

Shared by both clients' ship actions and invoked after each clean work-layer review and docs sync. A standalone ship resumes this phase; it does not waive missing plan, wording, verification, review, or design approvals. In Codex the `shipper` executes this procedure for the caller, then returns; it does not spawn itself or start another layer. Return hook/code failures to the caller for the owning role instead of editing source. Claude Code executes this through its native ship command.

## Check state and authorization

Read the issue and approved layer record, branch, `git status --short`, and complete change set against the recorded base, including untracked files. Refuse main. Confirm verification covers the final code and review findings are resolved. Stage only this layer's reviewed files, selected copy, and synced docs. Never include unrelated changes.

For explicitly authorized standalone documentation or workflow maintenance, the approved request and recorded base establish the scope. Issue linkage and progress records apply when an issue exists.

Honor existing permission to commit, publish, and update PR metadata. If missing, prepare the reviewed diff, proposed commit, PR title, and body, then request that permission. Do not repeat confirmation once authorized; sandbox/tool approvals still apply.

Establish the expected GitHub login from project or session instructions and verify `gh api user --jq .login` before remote writes. For automation acting on behalf of the maintainer of `rombolshak/ahlcg`, the expected login is `rombolshakov` unless the user explicitly specifies another account. Contributors working under their own accounts verify their own intended login. Check how Git authenticates to the target remote separately from GitHub CLI authentication and commit author configuration. With multiple accounts, use the repository's configured credential routing for the expected identity. Keep credentials out of tool output and leave other repositories' authentication settings alone. Resolve any identity mismatch before publishing. After the push, verify the actual actor through repository push activity or an equivalent authoritative record.

Fetch the intended base ref and inspect the relationship between the proposed head and the current base before submission. For an existing PR, check GitHub mergeability against its actual head and base. Resolve authorized conflicts on the PR branch and verify the resulting tree. If the base already contains an independent dependency fix, use those merged versions when resolving the conflict.

Identify one owner for each publication action. The shipper updates the requested PR metadata; the caller posts review replies and requests further reviews unless explicitly delegated. On interruption, read back local commits and remote PR state before retrying any operation.

## Commit with hooks

Use `area: what changed`, a lowercase imperative subject without a trailing period. Area is free-form, not conventional commits. Preserve session attribution requirements. Never use `--no-verify` or `npm run shove`. Fix hook failures through the owning phase and rerun affected checks and review before publishing changed code. For Windows command-line length failures, stage smaller groups and make descriptive commits within the same layer; do not bypass checks.

## Register and submit the stack

Inspect `gh stack --help`, `gh stack init --help`, `gh stack add --help`, `gh stack submit --help`, and `gh stack view` to establish the installed extension's behavior and current membership. Confirm the branches were registered when created by work. If resuming an unregistered first branch, adopt it with init as the installed help specifies. Use add to create a missing next branch from its predecessor, not to recreate a branch that already exists. Do not reinitialize an existing stack or register unrelated branches. The first PR targets main; each later PR targets its predecessor.

All submitted PRs must be **Ready for review**. Run `gh stack submit --auto --open` for unattended submission after authorization; publication authorization covers Ready PRs under this repository policy. If a submitted PR remains a draft, run `gh pr ready <number>` and verify `isDraft` is `false`. Check every PR created or updated by the submission; do not change unrelated PRs. It publishes and creates or updates the stack's PRs. Do not replace it with a separate `git push` / `gh pr create` workflow. Do not merge, force-push, or silently publish unrelated changes to earlier layers. If the extension is unavailable or requires an unexpected destructive operation, report the blocker and stop.

Discover the actual PR for the layer branch and read its URL, head, base, title, and body. Validate the proposed title against the naming rule below before updating its metadata using `gh pr edit <number> --title <title> --body-file <temporary-file>`. Use an actual UTF-8 temp file; never embed a multiline body in shell arguments. Preserve stack navigation or other extension-managed metadata when editing the body.

Read existing multiline bodies through structured JSON and decode the body field as a single string. Preserve Markdown line breaks, headings, lists, and managed sections through the edit. In PowerShell, avoid interpolating an array of CLI output lines into a string, which joins the lines with spaces. Read the submitted body back as JSON and check the formatting and intended content, allowing for line-ending normalization.

The PR title follows the same naming rule as commit subjects: `area: what changed`, with a free-form area, a lowercase imperative description, and no trailing period. It describes the full layer's concrete outcome; reuse a suitable commit subject when it covers the full layer. Validate this rule even when `gh stack submit` autogenerated the title. The body contains:

- What changed and why, written for a reviewer without the conversation.
- This layer's acceptance criteria and what remains for later layers.
- Approved Figma links when relevant.
- Actual verification commands and results, plus review outcome and docs updates.
- Stack position and predecessor/successor information, preserving tool-managed content.
- For issue-linked work, `Refs #<issue>` for intermediate layers and `Closes #<issue>` for the final layer covering the completed issue together with its predecessors.

Read back the PR metadata and confirm its URL, base, head, title, body, and `isDraft=false` before reporting success. A remaining draft is an incomplete submission. Check that the actual title follows the naming rule and describes the full layer, including after an autogenerated title from `gh stack submit`. Check current mergeability and report review approval and required CI status separately. Opening an issue-linked PR moves the board to Review through GitHub automation; do not duplicate that write. Iteration stays as set by work.

## Record and continue

For issue-linked work, record the layer's base, branch, commit, PR URL, validation and review outcome in the issue through an authorized write. Then return to work for the next layer. If submission partially succeeds or metadata editing fails, report exactly which local commits and remote PRs exist and stop before continuing. Resume from that state using the existing commits and PR.
