# Branches and releases

How the repository is branched, what `main` refuses, and how a version is released. The
steps of a sprint are in the [development process](process.md); this document says where
its commits go.

## In short

- **`main` is the only permanent branch.** It always builds and passes its tests, and
  every release is cut from it. There is no `develop` branch and no release branch.
- **All work happens on a short branch** and reaches `main` through a pull request.
  Nobody commits to `main` directly: not an agent, not the owner.
- **A release is a tag** `vX.Y.Z` on a commit of `main`. Pushing the tag publishes the
  packages to nuget.org.

`main` can be both the place where work is integrated and the place releases come from
because of how features are built here. A feature enters as contract: what is not
implemented throws `NotSupportedException` and its tests are skipped. A merged part of an
epic therefore never leaves `main` broken or half-working, and a sprint is merged as soon
as it closes instead of waiting for the whole epic.

## Branches

| Branch | Cut from | For | Lives | Merged by |
| --- | --- | --- | --- | --- |
| `main` | — | The integrated, green state; the source of every release | Always | — |
| `epic-<n>/sprint-<nn>-<name>` | `main` | One sprint of an epic, on the full track | Until the sprint closes | Pull request, squash |
| `fix/<name>`, `docs/<name>`, `chore/<name>` | `main` | The light track: a fix, a document, repository upkeep | A day or two | Pull request, squash |
| `refactor/<name>` | `main` | A refactoring sprint, named after the sprint it follows: `refactor/s13r` | Until it closes | Pull request, squash |

Examples: `epic-1/sprint-03-index-search`, `fix/child-reconnect-timeout`,
`docs/branching`.

- **Every pull request is squashed** into one commit of `main`, whose subject names the
  sprint or the change. The commits of a sprint — contract, tests, implementation, fixes —
  are never squashed on its branch. After the merge the branch is gone and the series is
  in one place, the pull request on GitHub: that is where "tests first" can be checked. A
  clone of the repository does not carry it.
- **One sprint of an epic at a time.** The next sprint branch is cut from `main` after the
  previous one is merged. Light-track branches may exist next to it.
- **A small change that comes up during a sprint goes into the branch of that sprint**,
  not into a branch of its own: a rule, a document, a file of the repository's settings,
  a sentence of documentation. The [development process](process.md#a-sprint-on-the-full-track)
  says what makes it part of the sprint. A light-track branch is for a change made while
  no sprint is open, or one that cannot wait for the open sprint.
- **A branch that fell behind `main` is updated by merging `main` into it.** A branch with
  an open pull request is never force-pushed.
- **The branch is deleted after the merge.**
- **Dependabot looks once a month** for newer versions of the actions that the workflows
  pin by commit ([`.github/dependabot.yml`](../../.github/dependabot.yml)) and opens a pull
  request for each, on a branch `dependabot/…` of its own. It is checked and merged as any
  pull request is.

A maintenance branch `release/<major>.<minor>`, cut from a release tag to fix a released
version after `main` has moved on, is not needed yet and is not set up. It is added when
the first such fix is.

## Who does what

- **An agent** commits to the work branch of its task and stops there. It does not push,
  open a pull request or merge unless the owner tells it to.
- **The coordinator** creates the sprint branch and, when the sprint is closed, reports
  that it is ready to merge.
- **The owner** pushes the branch or has it pushed, opens the pull request and merges it.
  Merging is the owner's approval; there is no second reviewer on GitHub. The review
  itself happened in the sprint, before the pull request.
- **With the owner's standing permission**, the coordinator does the owner's part for a
  closed sprint. When the sprint is closed and no decision of the owner is open, it
  pushes the branch, opens the pull request and squashes it into `main` once every job
  that CI runs for the pull request has passed, also a job that is not a required check.
  While a decision of the owner is open it does none of the three. The permission is
  given for an epic and recorded in its document; the closed sprint under it stands for
  the owner's approval, and the coordinator reports after the merge.
- **What the permission never covers.** A merge with a failed or missing job: a failed
  job reopens the sprint, its cause is fixed and reviewed as any finding is, and only
  then is the pull request merged. A force-push. A release tag. Applying a ruleset or
  changing a setting of the repository: a sprint that changes a ruleset file is merged
  like any other, and the coordinator reports that the owner has the ruleset to apply.

## What `main` refuses

The target ruleset is in
[`.github/rulesets/main.json`](../../.github/rulesets/main.json):

| Refused | Why |
| --- | --- |
| A direct push | Every change is seen as a pull request and checked by CI before it lands |
| A pull request missing a passing `build`, `windows`, `postgresql` or `arm64` check, or whose branch is behind `main` | `main` stays green: what was tested is what gets merged |
| A pull request with unresolved review conversations | A question asked on the change is answered before it lands |
| A force-push, or deleting the branch | History of `main` is never rewritten |
| A merge commit or a rebase-merge | Every change lands as one squashed commit; the squash is the only merge method of this repository |

The owner applies the ruleset to GitHub separately. Since 18 December 2026 GitHub
requires all four jobs of CI, as the file says.

No approving review is required, because there is one owner. Nobody is exempt, the
repository administrator included: agents act with the owner's credentials, so an
exemption for the owner would be an exemption for every agent. In an emergency the owner
switches the ruleset off in the repository settings, and on again afterwards.

CI runs on every pull request and on every push to `main`, also for a change that touches
only documents: a required check that does not run would block the pull request.

## Releases

- **Versions** follow semantic versioning. While the engine is not there the version is
  `0.x.y` with a pre-release label, for example `0.1.0-alpha.1`.
- **A release is made by the owner**: with `main` green, tag the commit and push the tag.
  The [Publish](../../.github/workflows/publish.yml) workflow builds, tests and packs that
  commit in a job that cannot publish, then pushes the packages to nuget.org from a job of
  its own in the environment `release`; it refuses a tag that is not on `main`.
- **A published version is public at once and stays.** nuget.org never deletes a version;
  it can only be unlisted. The first push of a package also takes its name there.
- **A release tag is permanent.** The ruleset in
  [`.github/rulesets/release-tags.json`](../../.github/rulesets/release-tags.json) refuses
  moving or deleting a `v*` tag. A wrong release is followed by a new version, never by a
  re-tag.
- **Only an administrator of the repository creates a release tag.** The ruleset in
  [`.github/rulesets/release-tag-creation.json`](../../.github/rulesets/release-tag-creation.json)
  refuses creating a `v*` tag to everyone else. It is a ruleset of its own because whoever
  may bypass a ruleset bypasses every rule of it: in `release-tags.json` the administrators
  could also move or delete a tag.
- **An agent does not create a release tag.** That ruleset cannot tell an agent from the
  owner, since agents act with the owner's credentials; this rule holds by this document.

```bash
git tag v0.1.0-alpha.1
```

```bash
git push origin v0.1.0-alpha.1
```

## Setting up publishing on nuget.org

The workflow stores no API key. It uses Trusted Publishing: nuget.org trusts this
repository's Publish workflow in the environment `release` and gives its push job a key
that lives for an hour. The job that builds and tests has no permission to ask for one.
The owner sets it up once, before the first release.

1. On GitHub, in the settings of this repository, **Environments**, an environment named
   `release`. Its protection rules are the owner's to set: with the owner as a required
   reviewer, for example, every push to nuget.org waits for his approval in the run. A
   workflow that names an environment that does not exist creates it without protection
   rules, so it is made before the first tag.

2. On nuget.org, signed in as the account that will own the packages: the user menu,
   **Trusted Publishing**, add a policy with

   | Field | Value |
   | --- | --- |
   | Repository Owner | the owner of this repository on GitHub |
   | Repository | `Moltaro.Lattice` |
   | Workflow File | `publish.yml` (the file name only) |
   | Environment | `release` |
   | Scope | push new packages and new versions of packages |
   | Package pattern | `Moltaro.Lattice*` |

   The pattern says which packages the policy may publish. An id without a star allows
   that one package only; `Moltaro.Lattice*` covers the packages of this repository and
   later ones with that prefix. A package whose id does not begin so needs the policy
   edited first.

3. On GitHub, in the settings of this repository, **Secrets and variables → Actions**, a
   repository secret `NUGET_USER` with the name of that nuget.org account: the profile
   name, not the e-mail address.

A new policy is active for seven days and stays active for good only after a first
publish through it. **Before the first release**, when more than seven days have passed
since the policy was created, the owner starts the seven days again on the policy's page
on nuget.org and then pushes the tag; otherwise nuget.org refuses the workflow's login.

## Setting it up on GitHub

The rules are files in the repository so that they can be reviewed, but GitHub does not
read them by itself. The owner applies them: once, after the first push, and again
whenever a file changes. With the GitHub CLI signed in as the owner, from the repository
root.

The first time, each file creates its ruleset, and so does a file added later:

```bash
gh api repos/{owner}/{repo}/rulesets --input .github/rulesets/main.json
```

```bash
gh api repos/{owner}/{repo}/rulesets --input .github/rulesets/release-tags.json
```

```bash
gh api repos/{owner}/{repo}/rulesets --input .github/rulesets/release-tag-creation.json
```

```bash
gh api -X PATCH repos/{owner}/{repo} -F allow_merge_commit=false -F allow_squash_merge=true -F allow_rebase_merge=false -F delete_branch_on_merge=true
```

When a file has changed, the ruleset that exists is replaced, not created again. The
first command lists the rulesets with their numbers; the second replaces the one whose
number is given with the content of the file:

```bash
gh api repos/{owner}/{repo}/rulesets
```

```bash
gh api -X PUT repos/{owner}/{repo}/rulesets/RULESET_ID --input .github/rulesets/main.json
```

A setting of the repository is not part of a ruleset. When the merge methods change, the
`PATCH` command above is run again as well, so that the repository and the ruleset agree.

The same can be done by hand. A new ruleset: repository **Settings → Rules → Rulesets →
New ruleset → Import a ruleset**. A changed one: open it there and edit it. The merge
methods of the repository are under **Settings → General → Pull Requests**.

GitHub enforces rulesets in a public repository on every plan, and in a private
repository only on a paid plan. While the repository is private on a free plan, the rules
hold by this document and by [AGENTS.md](../../AGENTS.md).

## The first commit

The repository starts with one commit made directly on `main`, before the rules are on.
Everything after it follows this document.
