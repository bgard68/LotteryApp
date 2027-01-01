# Lessons learned

Every defect and near-miss encountered while building this project: **what
caught it**, **why it happened**, **the fix applied**, and the generalizable
lesson - kept so the next phase (and the next project) doesn't repeat them.
A summary of which detector caught what is at the [end](#what-caught-what).

Back to the [main README](../README.md).

## 1. `dotnet new` templates clash with Central Package Management (NU1008)

**Symptom:** `dotnet new xunit` failed its post-create restore with
`error NU1008: PackageReference items cannot define a value for Version`.

**Cause:** the repo root `Directory.Packages.props` enables Central Package
Management for every project underneath, but the templates generate csproj
files with inline `Version="..."` attributes - CPM forbids inline versions.

**Fix:** rewrite the generated csprojs with version-less `PackageReference`
entries (versions live only in `Directory.Packages.props`).
**Lesson:** when CPM is on, expect every `dotnet new` template's restore to
fail until its csproj is cleaned; scaffold the csproj by hand or clean it
immediately after.

## 2. `TreatWarningsAsErrors` surfaced real dependency problems on first build

**Symptom:** first solution build failed with NU1601 (dbup-sqlserver resolved
to 6.0.16, not the pinned 6.0.4) and two NU1903 **known-vulnerability** errors
(`SQLitePCLRaw.lib.e_sqlite3` 2.1.11 via Microsoft.Data.Sqlite,
`Microsoft.OpenApi` 2.0.0 via Microsoft.AspNetCore.OpenApi).

**Fix:** pin `dbup-sqlserver` to the transitively-required 6.0.16, and add
direct references lifting the vulnerable transitive packages to patched
versions (`SQLitePCLRaw.bundle_e_sqlite3` 3.0.4, `Microsoft.OpenApi` 2.11.0),
verified against the NuGet flat-container API rather than guessing versions.
**Lesson:** warnings-as-errors plus NuGet audit turns "ship with a known CVE"
into a build break on day one - keep it on, and lift vulnerable transitives
with explicit top-level pins.

## 3. C# records compare collections by reference

**Symptom:** two repository round-trip tests failed: a `Draw` read back from
SQLite was "not equal" to the one written, despite identical values.

**Cause:** `Draw` is a record with an `IReadOnlyList<int> WhiteBalls` property.
Record value-equality compares that property with `EqualityComparer<T>.Default`
- reference equality for collections - so a rehydrated list never matches.

**Fix:** custom `Equals`/`GetHashCode` on the record using
`SequenceEqual` for the white balls. Fixed in the domain type, not the tests -
draws being value-equal is real domain behavior.
**Lesson:** records + collection properties silently break value semantics;
override equality (or use immutable value collections) whenever a record
carries a list.

## 4. Windows PowerShell 5.1 hides HTTP error bodies

**Symptom:** the smoke test's error-condition checks failed even though the
API returned the correct 400/404 status codes - the assertions on the response
body matched nothing.

**Cause:** in Windows PowerShell 5.1, `Invoke-WebRequest` throws on non-2xx
and the error body is not reliably on `$_.ErrorDetails.Message`; it must be
read from `$_.Exception.Response.GetResponseStream()`.

**Fix:** the smoke test's catch block now tries `ErrorDetails` first
(PowerShell 7+) and falls back to reading the response stream (5.1).
**Lesson:** scripts intended to run in CI (pwsh 7) and locally (5.1) need the
dual path, or a `#requires` pin to one shell.

## 5. `git add --renormalize` does not stage new files

**Symptom:** while rebuilding history, the Phase 1 code commit came up empty -
`git add -A --renormalize` left every new file untracked.

**Cause:** `--renormalize` implies update-only semantics: it re-checks
line-ending normalization for **already-tracked** files and ignores untracked
ones, even when combined with `-A`.

**Fix:** `git add -A` (stage everything) as a separate step; renormalize is
only for re-applying changed `.gitattributes` to an existing tree.
**Lesson:** `--renormalize` is not "add plus normalize" - it changes the
meaning of the whole command.

## 6. The era table had to be proven against real data, not written from memory

**Symptom / risk:** the rule-era table (which number ranges were valid in which
years) was drafted from documented rule-change dates. Any wrong boundary would
either fail the import or, worse, validate bad data.

**Fix:** the era-coverage test runs `EraValidator` over all 4,493 committed
historical draws - every draw must fit its era. Getting this green required
seven Powerball eras (back to 1992) and five Mega Millions eras, including the
easy-to-miss 2012 Powerball special-ball reduction (39 -> 35) and the April
2025 Mega Millions revamp (25 -> 24).
**Lesson:** reference data transcribed from documentation is a hypothesis
until validated against the full real dataset; commit the dataset and make the
validation a permanent test. (A weekly scheduled CI run of the same suite will
catch *future* rule changes within days.)

## 7. GitHub template `.gitignore` files are not a safe default

**Observation from repo setup:** the stock Visual Studio `.gitignore` template
is ~350 lines of mostly-dead rules, and the common `.vscode/` +
`!.vscode/settings.json` pattern found in the wild **silently does nothing** -
negations cannot re-include files under an ignored *directory*; the working
idiom is `.vscode/*` (ignore contents) plus negations.
**Lesson:** curate the ignore file to the actual stack, comment the why, and
use the `dir/*` + `!dir/file` idiom when re-including; verify with
`git check-ignore -v`.

## 8. The undocumented-endpoint risk materialized - before a line of feed code was written (Phase 2)

**Symptom:** the powerball.com JSON API the design named as the jackpot source
(`/api/v1/estimates/powerball?_format=json`) no longer exists: it now returns
the SPA homepage, the site is server-rendered (no XHR data calls to borrow),
and it sits behind bot protection that empty-handed both PowerShell and curl.

**Fix:** the design's own fallback: draw dates come from schedule math (never
needed a feed), Powerball jackpot amounts are null end-to-end and hidden in
the UI, and a best-effort adapter (with a contract test for the old payload
shape) stays in place should MUSL restore an endpoint. Mega Millions' service
works fully and supplies estimate, cash value, and rollover status.
**Lesson:** treat every undocumented endpoint as already dead when designing -
"nullable + hide gracefully + fallback for the critical part" meant this
discovery cost an hour, not a redesign. Probe sources *before* building
against them.

**Postscript:** a replacement source surfaced by probing sibling government
sites: the NY Lottery's own site API
(`nylottery.ny.gov/nyl-api/games/powerball/draws`) serves the estimated
jackpot and cash value as clean JSON, matching powerball.com's display
exactly. It is now the primary Powerball jackpot source, with the retired
MUSL adapter demoted to fallback. Second lesson: when an official API dies,
check the *state lottery sites* that display the same numbers - one of them
is usually serving JSON to its own frontend without bot protection.

## 9. Windows PowerShell can't decompress modern web responses

**Symptom:** probing endpoints with `Invoke-WebRequest`/`Invoke-RestMethod`
returned binary garbage (Brotli-compressed bodies PS 5.1 cannot decode), and
`curl.exe --compressed` returned empty (bot-protected TLS). The endpoint's
true status was only visible in a real browser.

**Lesson:** when probing an API, garbage or empty output is not proof the
endpoint is dead - check compression (`Accept-Encoding`) and bot protection
before concluding; a real browser is the ground truth.

## 10. xUnit InlineData cannot widen int to long?

**Symptom:** `[InlineData("$633 Million", 633_000_000)]` into a
`long? expected` parameter failed at runtime with "Object of type
'System.Int32' cannot be converted to type 'System.Nullable`1[System.Int64]'" -
xUnit stores InlineData values as boxed objects and does not perform numeric
widening into nullable parameters.

**Fix:** explicit `L` suffixes (`633_000_000L`).
**Lesson:** InlineData literals must match the parameter type exactly when the
parameter is nullable; the C# compiler's implicit conversions don't apply to
boxed theory data.

## 11. Typed HttpClients must not be captured by singletons

**Near-miss during DI wiring:** the first draft registered feed adapters
(typed `HttpClient` classes) as singletons. A singleton captures one
`HttpClient` forever, which defeats `IHttpClientFactory`'s handler rotation
and eventually causes stale-DNS failures in long-running services.

**Fix:** feeds and the `RefreshGame` use case that consumes them are
transient; the hosted service resolves them through a scope per refresh cycle.
**Lesson:** anything registered via `AddHttpClient<T>` is transient by
contract - every consumer up the chain must be transient/scoped, or resolve
through `IServiceScopeFactory`.

## 12. GitHub `.github/README.md` shadows the root README

**Near-miss while writing docs:** GitHub's README display precedence is
`.github/` > repo root > `docs/`. Dropping a "workflows readme" at
`.github/README.md` would have replaced the main project README on the repo
home page. The workflows doc lives at `.github/workflows/README.md` instead.
**Lesson:** never place a README directly in `.github/` unless you intend it
to be the repo's displayed README.

## 13. Vite's dev proxy reports a dead backend as 500-with-empty-body (Phase 3)

**Symptom (user-reported):** clicking "Generate picks" in the Angular app
showed a generic "Something went wrong - try again". The API endpoint itself
was fine - the .NET backend simply wasn't running while the frontend dev
server was.

**Cause, two layers deep:** (1) local dev is a two-process setup (Angular dev
server + API) and nothing surfaced that the second process was down; (2) when
its proxy target refuses connections, Angular's Vite-based dev server responds
**HTTP 500 with an empty body** - not the 502/504 a classic gateway returns -
so a naive "is this a gateway error?" status check misclassifies it as a real
server error, and the store's generic catch hid the root cause.

**Fix:** the HTTP adapter classifies status 0, 502, 503, 504, *and*
500-with-empty-body (a real API 500 always carries a problem-details body)
into a typed `ApiUnreachableError`; the stores map it to "Can't reach the
lottery API. If you're running locally, start the backend first." Spec-covered,
and verified live in both states. Troubleshooting documented in
`lottery-web/README.md`.
**Lesson:** never collapse transport failures and server failures into one
generic catch - classify at the adapter (the only layer that knows HTTP), and
learn your dev proxy's actual failure signature by observing it, not assuming
gateway conventions.

## 14. PowerShell 5.1 mangles embedded double quotes in native command arguments

**Symptom:** `git commit -m @'...'@` with a here-string containing a quoted
phrase ("Something went wrong") failed bizarrely - git saw the message split
into multiple pathspec arguments.

**Cause:** Windows PowerShell 5.1's native-argument encoding re-quotes
arguments containing embedded double quotes incorrectly, splitting the
here-string at the quotes.

**Fix:** write the message to a temp file and use `git commit -F <file>` -
immune to every quoting rule.
**Lesson:** for multi-line native-command input containing quotes in PS 5.1,
pass a file, not an argument.

## 15. The rate limit was tighter than normal use

**Symptom (user-reported):** clicking "Generate picks" showed a generic
"Something went wrong - try again" - while previously-loaded results still sat
on screen, making it look self-contradictory. The API log showed
`429 Too Many Requests`.

**Cause:** the per-IP ceiling was 60 requests/minute. A 5-ticket check is 5
API calls and a page load is ~5 more, so an actively clicking user crossed it
in ordinary use. The frontend then lumped 429 into its generic catch, hiding
which limit had been hit.

**Fix:** default raised to 120/minute and made configurable
(`RateLimit:PermitPerMinute`); the adapter now throws a typed
`RateLimitedError` mapped to "Checking a little too fast - wait a few seconds
and try again."
**Lesson:** size a rate limit against the app's own busiest legitimate
interaction (here: one click = N calls), not against a round number - and give
every distinct failure mode its own message, or the limit becomes
indistinguishable from a bug.

## 16. History rows all rendered the same numbers

**Symptom (user-reported):** every row of the check-history list showed an
identical set of six numbers, making the results look broken.

**Cause:** a display error - the match rows rendered *the user's ticket* with
matching balls flashing, so all 72 rows repeated the same numbers. The backend
was already returning each drawing's numbers
(`drawnWhiteBalls`/`drawnSpecial`); the template simply bound the wrong source.

**Fix:** rows now render the drawing's winning numbers with the balls that
appear on the user's ticket flashing, and the hint text states that convention
explicitly.
**Lesson:** when a list renders the same data in every row, that is the bug -
and it is invisible to unit tests, which is exactly why UI changes get looked
at in a browser here rather than declared done.

## 17. A threshold change flooded the "big wins" panel

**Symptom (user-reported):** the big-win callout filled with a dozen $7
prizes, losing all signal.

**Cause:** I interpreted "3 or more numbers plus the Powerball" as *3 total
matched numbers counting the special ball*, which admits `Match 2 + Powerball`.
Across 1,971 drawings nearly every ticket has several of those.

**Fix:** threshold restored to 3+ matching **white** balls AND the special
ball ($100 tier and up), with the rule spelled out in the panel title.
**Lesson:** when a requirement counts things, confirm *which* things before
implementing - and sanity-check a threshold against the data volume it will
face, because "rare" over 1,971 drawings is a very different bar than "rare"
over one.

## 18. The committed API client drifted from the backend contract

**Symptom:** the new OpenAPI drift check failed on its very first CI run.

**Cause:** the multi-ticket feature added a `count` query parameter to
`/api/{game}/generate`, but the committed `schema.d.ts` was never regenerated -
exactly the drift the check exists to prevent, already present before the check
was written.

**Fix:** regenerated from the live document and committed; the check now
guards every push.
**Lesson:** generated artifacts committed to a repo *will* go stale silently -
a regenerate-and-diff CI step is the only thing that makes
"generated from the contract" true rather than aspirational. Adding one to an
existing repo usually finds drift immediately.

## 19. The dev server served a stale bundle after a branch switch

**Symptom:** browser verification showed old UI (once, an empty page) while
tests passed and the code on disk was correct. Happened twice.

**Cause:** `lottery-web/` exists only on the `frontend` branch. Switching to
`main` while `ng serve` was running deleted the files under its watcher; the
rebuild failed (`Cannot find tsconfig file`) and it kept serving the last good
bundle.

**Fix:** restart `ng serve` after any branch switch; stop dev servers before
switching deliberately.
**Lesson:** file-watching dev servers assume a stable working tree - branch
switches violate that assumption silently, and the symptom (stale UI) looks
like a code bug rather than a tooling one.

## What caught what

| Detector | Entries |
|---|---|
| Compiler / build gates (warnings-as-errors, NuGet audit, CPM) | 1, 2 |
| Automated tests | 3, 6, 10 |
| CI checks (OpenAPI drift) | 18 |
| Live smoke test | 4 |
| Pre-implementation probing | 8, 9 |
| Self-review during implementation | 7, 11, 12 |
| Browser verification | 19 |
| Tooling errors surfaced immediately | 5, 14 |
| User report | 13, 15, 16, 17 |

Fifteen of nineteen were caught by automation or deliberate verification before
a user saw them - the argument for keeping the gates strict, since
warnings-as-errors, the real-instance smoke test, and the drift check each
paid for themselves within days of existing. The four user-reported defects
share a trait: **all were presentation or threshold decisions, not logic
errors.** The domain code was correct every time; the mistake was in what got
displayed (16), what got hidden (13), where a boundary was drawn (17), or how
generous a limit was (15). That is precisely the class of defect unit tests
cannot catch.

## 20. Dependabot PRs failed locked-mode restore

**Symptom:** CI failed with `NU1004` on the first Dependabot NuGet PR to run
under the new workflow: the lock file said 6.1.1, central package management
said 6.1.6, and `dotnet restore --locked-mode` refused the mismatch.

**Cause:** this repo commits `packages.lock.json` and restores locked (a
deliberate reproducibility gate). Dependabot updates
`Directory.Packages.props` but does not regenerate the lock files - so every
NuGet update PR arrives self-inconsistent. The two features are individually
correct and jointly broken.

**Fix:** regenerate on the PR branch (`dotnet restore --force-evaluate`),
verify build + tests, and push the lock files to the same PR. Recorded in the
dependency-update policy so future updates do this as a matter of course.
**Lesson:** every gate you add changes what "a passing dependency update"
requires - when you turn on locked-mode restore, automated update PRs inherit
a new manual step until tooling catches up.

## 21. Security configuration drifted silently as the project changed shape

**Symptom:** an on-demand audit (prompted by the user, not by any process)
found four gaps at once - the entire frontend had no CodeQL or Dependabot
coverage, CodeQL ran in reduced-fidelity buildless mode, SECURITY.md pointed
at a reporting feature that was never enabled, and neither branch was
protected - plus seven dependency PRs sitting untriaged. Every finding is
recorded individually in SECURITY-POSTURE.md (F1-F4); this entry is the root
cause they share.

**Cause:** security settings were configured once, at repo creation, when the
project was C#-only with a single branch - and were correct for that shape.
The architecture then changed underneath them: the frontend branch appeared
with a new language and package ecosystem, the never-merge policy made it a
separate world, and CI arrived expecting protection that was still "planned".
Nothing forced a re-check because **configuration does not fail loudly** -
wrong code breaks a test, but a branch CodeQL silently does not cover stays
green forever. Each phase rigorously verified its own new code while the
cross-cutting settings quietly went stale. Contributing failure: noticing
without scheduling (the stale Dependabot PRs were spotted early and left for
"later") is the same as not noticing.

**Fix:** the audit itself, plus SECURITY-POSTURE.md as the living record of
what is enabled and why - a written claim that can be re-verified, unlike a
memory of having clicked a setting once.
**Second instance, found later:** the documented `dotnet user-secrets` path
could not run at all, because no `UserSecretsId` was ever added to the project
(audit finding F5) - an instruction written but never executed, exactly like
the disabled reporting feature in F3.

**Lesson:** audit settings at every phase boundary, not once at setup. Any
change to the repo's *shape* - a new branch, language, package ecosystem, or
workflow - should trigger the question "does the security and CI
configuration still match?" Config needs the same verification cadence as
code, precisely because it has no tests to fail on its behalf. And every
documented security procedure should be **run once** before it is published -
an instruction nobody has executed is a guess.

## 22. .NET 9+ removed Swagger UI, so a fresh API has no docs page

**Symptom:** running the API from Visual Studio opens the browser at
`https://localhost:7012/` and shows **HTTP 404**. The expectation - formed by
a decade of ASP.NET Core templates - is a Swagger page.

**Cause:** two separate things, both correct behaviour:

1. **The API has no route at `/`.** It serves `/api/{game}/...`, `/healthz`
   and `/openapi/v1.json`; nothing was mapped to the root, and
   `launchSettings.json` had `launchBrowser: true` with no `launchUrl`, so the
   browser landed exactly where nothing exists.
2. **There is no Swagger UI to land on.** .NET 9 removed Swashbuckle from the
   web templates. The built-in replacement, `AddOpenApi()` / `MapOpenApi()`,
   generates the OpenAPI *document* only - it ships no user interface at all.
   This project chose the built-in generator deliberately (decision D1), which
   also means it inherited the missing UI.

**Fix:** map a root index that describes the API (games, endpoints, links to
the document and health check) so the base URL is informative rather than a
404, and add **Scalar** (`Scalar.AspNetCore`) for an interactive reference at
`/scalar` in Development only - the document stays public, but a browsable UI
is not something a production API needs to expose. `launchUrl` points there so
Visual Studio opens something useful.
**Lesson:** when a framework removes a batteries-included default, the gap is
silent - nothing errors, you just get a 404 where a page used to be. Verify
what the *base URL* of a service actually returns; it is the first thing any
human hitting the service will see, and it is easy to never test because no
automated check ever browses it.

## 23. A RID-specific publish silently rewrites the lock files

**Symptom:** trimming the deployment payload with
`dotnet publish -r linux-x64` worked locally, but CI then failed every
project with `NU1004: The project's runtime identifiers have changed`.

**Cause:** the publish performed an implicit restore *for that RID*, which
rewrote the committed `packages.lock.json` files to include linux-x64 assets.
Those rewritten files were committed along with the workflow change. CI's
restore runs **without** a RID and in `--locked-mode`, so the lock files it
found no longer matched the projects it was restoring - the mirror image of
the Dependabot lock-file mismatch in the dependency policy.

**Fix:** declare the target explicitly -
`<RuntimeIdentifiers>linux-x64</RuntimeIdentifiers>` in
`Directory.Build.props` - so the RID is part of the normal restore graph.
Both paths then agree: a plain locked-mode restore and a
`publish -r linux-x64` produce the same lock content.
**Lesson:** committed lock files make the *restore graph* part of your source,
so any flag that changes that graph - a RID, a target framework, a package
addition - has to be declared in the project rather than passed ad hoc on one
command. Otherwise the flag silently edits a committed file and the next
locked restore rejects it.

## 24. The provisioning script had never been run

**Symptom:** the first real run of `provision-azure.ps1` died immediately at
the resource-group existence check, and after that fix died again on
`az webapp create`.

**Cause, both times:** Windows PowerShell 5.1 wraps every stderr line from a
native command in an ErrorRecord, and `$ErrorActionPreference = 'Stop'` makes
those terminating. `az ... show` writes to stderr when a resource is absent -
which is the *normal answer* for an existence check, not a failure - and
`az webapp create` emits a harmless deprecation WARNING on stderr. Neither is
an error; both killed the script.

**Fix:** the az helpers drop to `'Continue'` for the duration of the call,
judge success by `$LASTEXITCODE` alone, and filter ErrorRecords out before
parsing JSON. An `Invoke-AzOptional` helper covers calls that legitimately
fail when the resource already exists.

**The real lesson is not about PowerShell.** This is the same failure as F3
(a security policy pointing at a disabled feature) and F5 (a documented
user-secrets command that could not run): **a script written, documented in
detail, and never executed.** It was committed with confident prose about what
it would do, and the first two things it actually did were crash. Having
already written that lesson down twice did not prevent a third instance -
which suggests the rule needs to be mechanical rather than remembered:
anything executable ships only after it has been run, or it ships explicitly
labelled as unverified.

## 25. A missing directory became a crash loop that burned a day's CPU quota

**Symptom:** the first deployment to Azure succeeded, then every endpoint
returned **503**. The App Service reported `state: QuotaExceeded` and Azure
served its own "Web App - Unavailable" page. An entire day's F1 allowance -
60 CPU-minutes - was gone within roughly fifteen minutes of the app existing.

**Cause:** the provisioning script set the connection string to
`Data Source=/home/data/lottery.db`, and **nothing created `/home/data`**.
SQLite creates database *files*; it never creates *directories*. On a fresh
App Service that path does not exist, so startup threw
"unable to open database file".

That alone would be a small bug. What made it expensive was the **feedback
loop**: startup work ran before `app.Run()`, so the exception killed the
process; App Service restarted it; it failed again. Metrics recorded
**51 worker stop requests**. Each attempt re-ran migrations and re-attempted
the 4,493-row seed from scratch, because the import ledger is only written on
success. Fifty-one failed seedings is what consumed the quota - not the cost
of seeding once, which is trivial.

**Why nothing caught it:** every repository test used a path under the system
temp directory, which always exists. The one condition that mattered in
production - a directory that is absent - was the one condition never
exercised. The local run had the same blind spot: `lottery.db` sat beside the
binary in a directory that obviously existed.

**Fixes applied, in order of value:**

1. **The bug.** `SqliteConnectionFactory` now creates the parent directory at
   construction, before anything connects. Handles `:memory:` and
   directory-less relative paths.
2. **The regression test.** `SqliteDirectoryTests` opens a database in a
   directory that does not exist, and runs migrations against a nested missing
   path. Verified honestly: with the fix disabled, 2 of 4 tests fail.
3. **The loop.** Startup database work is wrapped in a `try`/`catch` that logs
   `LogCritical` **including the connection string in use** and lets the app
   start anyway. It fails loudly and *once* instead of restarting forever.
4. **The signal.** `/healthz` now runs a real `DatabaseHealthCheck` - a cheap
   count query proving connectivity, schema, and seeded data. A process that
   is running but cannot read its data now reports **Unhealthy** instead of
   answering "OK" while every real request 500s.

**Being proactive about this class of failure:**

- **Never let startup work kill the process on a platform that restarts you.**
  App Service, Kubernetes and systemd all restart on exit, which converts one
  configuration error into an unbounded resource burn. Catch, log, stay up,
  report unhealthy - a dead-but-diagnosable instance beats an invisible loop.
- **Health checks must ask the dependency, not the process.** "The web server
  answered" proves nothing about whether the app can work.
- **Test the absence, not just the presence.** Missing directory, missing file,
  missing environment variable, empty database. Tests that only run in
  well-formed environments certify nothing about a fresh one.
- **Read the platform's own counters before theorising.** `WPStopRequests: 51`
  identified a restart loop in seconds and disproved my first explanation
  (that seeding over network storage was inherently expensive). Quota state,
  restart counts and usage metrics are all one CLI call away.
- **Environment parity is where these hide.** The bug needed three things
  present at once - a path with a directory component, that directory being
  absent, and a platform that restarts on exit. No local run had all three.
  When production differs structurally from dev, enumerate the differences and
  test each one deliberately.

### Postscript: the recovery took two minutes, and I proposed thirteen hours

Having established that the quota was drained, the plan was to **wait until
midnight UTC** for the daily reset - a 13-hour pause - and I began setting up
a scheduled deployment to fire afterwards. The user asked whether deleting the
resource group and redeploying would bypass the quota instead. It does: the
allowance is per App Service plan, so a new plan starts fresh. Dropping just
the app and plan and re-running the idempotent provisioning script took about
two minutes and cost nothing.

**The reasoning failure is worth more than the technique.** I had already
proved the quota was per-plan minutes earlier - that was my own evidence for
why the other two free apps were unaffected. Having established that the
constraint was scoped to a resource I could recreate for free, I never asked
the obvious follow-up: *then why wait for it to reset?* I treated an
environmental limit as immovable because it arrived labelled "daily quota",
and started engineering around the delay instead of removing it.

**The generalizable rule:** when you diagnose the *scope* of a constraint,
immediately ask what that scope implies. A limit attached to a resource you
own, can destroy, and can recreate for free is not a limit - it is a state you
are choosing to keep. Before scheduling work around a wait, check whether the
thing being waited on can simply be replaced. And when someone proposes a
faster path, test it against the evidence you already have rather than the
plan you already made.

## 26. PowerShell's pipe corrupted a secret, and the failure surfaced far away

**Symptom:** the first frontend deployment failed with
`deployment_token provided was invalid`, despite the token having been read
directly from Azure moments earlier by the provisioning script.

**Cause:** the script piped it into GitHub:

```powershell
$swaToken | & gh secret set AZURE_STATIC_WEB_APPS_API_TOKEN --repo $repoSlug
```

PowerShell **appends a newline when piping to a native command's stdin**, so
the stored secret carried a trailing character. Nothing complained: `gh`
accepted it, the secret existed, and the value was unreadable afterwards by
design. The corruption only surfaced later, in a different system, as an
authentication failure with no hint of whitespace.

**Fix:** pass the value as an argument (`--body`) rather than through the pipe.
It is briefly visible in the local process list - a smaller risk than a
deployment pipeline that cannot authenticate - and it never touches disk.

**Lesson:** treat *any* value crossing a shell boundary as
whitespace-sensitive, and be especially wary with secrets, because the usual
feedback loop is missing - you cannot read the stored value back to compare it.
The bug is invisible at the point of failure and only manifests in a remote
system that says nothing more useful than "invalid". Where a value must be
exact, prefer an explicit argument or `printf '%s'` over a pipeline, and
verify by *using* the credential rather than by observing that the write
succeeded.

## 27. Hardening an endpoint broke the deploy gate that was watching it

**Symptom:** the post-deploy smoke test failed with **15 failures, 12 passed**.
Every assertion expecting a 400 or a 404 reported 500, `/draws` reported 500,
and `/internal/refresh` reported 500. It read like a catastrophic regression -
except the live API, queried by hand a minute later, answered `/draws` 200,
unknown game 404, and `count=0` 400. All correct.

**Two unrelated causes wearing one costume.**

*The real one:* the F8 fix set `Refresh:Key`, so `POST /internal/refresh` now
returns 401 without the header. The smoke test asserted a flat `200`. Securing
the endpoint invalidated the test that guarded it - and because that test had
been correct for weeks, the failure looked like the deploy rather than the
hardening.

*The noisy one:* the other 14 failures were a **cold-start race**. The smoke
test fires the instant `webapps-deploy` returns, while App Service is still
recycling; requests landing in that window get 500. The interleaved pass/fail
pattern (`generate` passes at 15:00:13, `draws` fails at 15:00:14) is the
signature - a genuine breakage does not repair itself between two requests one
second apart.

**Fix:** the script now polls `/healthz` until the host answers before
asserting anything, and treats the refresh guard as something to *test* rather
than assume. Given a key it asserts both directions - the keyed call succeeds
**and** an unkeyed call is rejected with 401. Given no key it accepts 200 or
401, because "open" is correct locally where no key is configured. The deploy
workflow passes the secret through the environment, never as an argument, so
it cannot surface in a command line.

Verified both ways before merging: 27 checks green with no key ("internal
refresh (guarded)"), 28 green with one.

**Lessons.** First: a security change has a blast radius that includes your own
tests, and the deploy gate is the most likely casualty precisely because it
exercises everything. When you harden something, grep the test suite for it in
the same change. Second: when a smoke test fails wholesale, query the target by
hand before believing it - 15 failures and 12 passes is not what a broken
deployment looks like, and the shape of the failure was the diagnosis. Third:
any check that runs immediately after a deploy needs a readiness wait, or it is
partly measuring startup timing rather than correctness.

## 28. Two verification traps found while hardening the infrastructure

Neither was an application bug. Both would have led to the wrong conclusion,
and one of them nearly led to a wrong code change.

**The environment was not the one under test.** Verifying a newly added
Content-Security-Policy with

```bash
ASPNETCORE_ENVIRONMENT=Production dotnet run --project src/Lottery.Api
```

showed every other security header but no CSP. The header is deliberately
skipped in Development (Scalar is a real HTML page and `default-src 'none'`
would break it), so the obvious reading was "the environment check is wrong".

It wasn't. **`dotnet run` applies `launchSettings.json`**, which sets
`ASPNETCORE_ENVIRONMENT=Development` and overrides the variable on the command
line. `--no-launch-profile` produced a genuine Production run and the header was
there all along.

**Lesson:** when a control appears missing, prove which environment you are
actually in before touching the code. The next step would have been "fix" a
correct conditional.

**A CLI failure that was not the thing it named.** `az role assignment create`
returned `MissingSubscription` under Git Bash even with a fully-qualified
`--scope` and an explicit `--subscription`. Running the identical command from
PowerShell worked immediately. A shell or auth-context quirk - but read at face
value it says the subscription is wrong, which would send you auditing Azure
rather than switching shells.

**Lesson:** an error message names a symptom, not always a cause. Before
believing a cloud-side problem, try the same call from a different client.

### The prevention that generalised

Both fixes in that round shipped with a guard, and the guards were pointed at
the thing that actually ships:

- API security headers: five smoke-test assertions, including one that asserts
  the **absence** of the `Server` header. The suite went 28 to 32 checks.
- Frontend security headers: `npm run check:swa`, run in CI against **`dist/`,
  not the source tree**.

That second choice is the one worth repeating. `staticwebapp.config.json` only
reaches Azure if the asset pipeline copies it, and a site deployed without it
**works perfectly** - every page renders, every request succeeds, and the only
difference is that the security headers are gone. A test against the source
file would have passed while production was unprotected.

**Lesson:** when a control can go missing without breaking anything, test the
artefact that gets deployed, not the file in the repository. And verify the test
fails when the control is removed - a green assertion that cannot go red is
decoration.

### Postscript: the same trap, one hour later, in CI

The lesson above was written, committed - and then CI failed on it.

The new smoke-test assertion went red with `header: CSP lockdown (got '')`,
**31 passed, 1 failed**. The cause was identical to the one just documented:
`ci.yml` starts the API with a bare `dotnet run`, which applies
`launchSettings.json`, which forces Development, where the CSP is deliberately
not sent. The header was correct; the harness was testing the wrong
configuration - exactly as it had been locally an hour earlier.

Knowing about a trap is not the same as having removed it. The local fix used
`--no-launch-profile` on one command line; the CI workflow was a second place
with the same defect and nothing connected them.

**Fix:** the CI gate now starts the API with
`ASPNETCORE_ENVIRONMENT=Production ... --no-launch-profile`, so it exercises the
configuration that actually ships.

**Lesson:** when a fix is "pass this flag", find every place that invokes the
same command before calling it done. A lesson written into a document changes
nothing on its own - only the flag in the workflow does. The saving grace here
is that the gate caught it: the assertion was doing its job on its very first
run, which is the strongest evidence it was worth adding.

## 29. Telling a platform outage apart from your own mistake

**Symptom:** three consecutive Static Web Apps deploys failed, immediately after
merging a change that added `staticwebapp.config.json` for the first time. The
obvious reading - "the new config broke the deploy" - was wrong, and acting on
it would have meant reverting a correct security fix.

**What the log actually said:**

```
Using 'staticwebapp.config.json' file for configuration information,
'routes.json' will be ignored.
...
We are currently experiencing problems communicating with our content server.
Please try again later or file an issue if this behavior continues.
```

Azure **parsed and accepted** the config, then failed inside its own content
service one line later. Read carefully, the log exonerates the change it appears
to indict.

**The evidence that settled it**, in order of weight:

1. **A sibling service deployed fine in the same minute.** App Service published
   successfully while Static Web Apps failed - so credentials, OIDC federation
   and the subscription were all healthy. This is the strongest signal available
   and it costs nothing to check.
2. **The failure came after acceptance.** The config was validated before the
   error, so it was not rejected.
3. **The control plane was also unwell** - `az staticwebapp show` returned
   `RemoteDisconnected` in the same window.
4. **The error names their infrastructure**, and says "try again later".
5. **A bad deployment token fails differently** - lesson 26 is what that looks
   like, and this was not it.

**What was NOT done:** no revert, no config edit, no retry loop. Three attempts
across two trigger types is enough to establish a pattern; a fourth proves
nothing and hammering a struggling service is not diagnosis.

**The safety property worth noticing.** A failed SWA upload leaves the previous
version serving - the site stayed fully functional throughout, on the old build.
That is also why the deploy concurrency group added in the same round uses
`cancel-in-progress: false`: a half-finished deploy is worse than a queued one,
and the same instinct applies to both.

**Lesson:** when a deploy fails right after your change, the cheapest
disambiguation is to find something *else* that deployed in the same window. If
a sibling service succeeded with the same credentials, the problem is not yours.
Read the log for what was accepted before the failure, not just the red line at
the bottom - a message that names the platform's own component and tells you to
retry is describing itself, not you.

**How it ended:** within the hour the control plane recovered first - the same
ARM call that had been dropping connections began answering - and the deploy
attempted immediately after succeeded. The recovering management plane was the
tell that a retry had become worth one attempt; nothing on our side changed.

## 30. The feed that promised to degrade gracefully threw instead

**Symptom:** none in production - yet. Found while writing negative tests for
the test-suite expansion: `MegaMillionsJackpotFeed`'s doc comment promises
"any shape change degrades to null rather than throwing", but a non-XML body
(a bot challenge or outage page - exactly what lesson 8 records happening to
powerball.com) threw `XmlException` from the unguarded `XDocument.Parse`, and
malformed JSON inside the XML wrapper threw `JsonException`. `RefreshGame`
catches only `HttpRequestException`/`TaskCanceledException`/
`InvalidOperationException`, so either exception escaped the
jackpot-is-optional design: the background service logged a failed cycle, and
`POST /internal/refresh` would have returned 500.

**How found:** turning the documented contract into planted-input tests. A
fixture serving an HTML page where XML was expected failed before any fix
existed. The tell was **asymmetry among siblings**: the NY Lottery and
powerball.com adapters both wrap their parsing in defensive catches; the Mega
Millions adapter - the one whose source had never yet misbehaved - was the one
of three without a guard.

**Fix:** the parse is wrapped in a
`when (ex is HttpRequestException or XmlException or JsonException)` filter
returning null, with regression tests in `FeedParsingTests`
(`MegaMillions_NonXmlBody_DegradesToNull`,
`MegaMillions_BodyThatIsNotJson_DegradesToNull`) planting each malformed
shape. Two parallel branches found and fixed this bug independently in the
same week - converging on the same guard is decent evidence it is the right
one.
**Lesson:** a documented failure-mode promise is a test obligation - every
input the doc claims to survive gets planted in a test, or the promise is
prose. And when several adapters share a contract, diff them against each
other: the guard two of them have and one lacks is a bug waiting for the
third source to have a bad day.

## 31. The test host's config overrides arrived after the app had already read them

**Symptom:** 4 of the first 63 in-process API tests failed in ways that made
no shared sense: the temp database file was never created (a stray
`lottery.db` appeared in the test bin instead), the tiny-permit rate-limit
host never returned a 429, and the configured CORS origin was never echoed -
while the `Refresh:Key` guard tests, also driven by config overrides, passed.

**Cause:** with minimal hosting, `WebApplicationFactory`'s
`ConfigureAppConfiguration` sources are appended **after Program.cs's
top-level statements have already executed** - so every value read during
service registration (`GetValue` for the rate limit, `GetSection` for CORS,
`GetConnectionString` inside `AddInfrastructure`) saw the defaults, while
values read per-request through injected `IConfiguration` (`Refresh:Key`) saw
the overrides. The pass/fail split between the two kinds of config tests was
the diagnostic signature: an in-process host has **two configuration epochs**,
registration-time and request-time.

**Fix:** startup-read keys that no appsettings file defines travel via
`UseSetting` (host configuration, present from the first read); the
connection string - which `appsettings.Development.json` would out-rank in
either mechanism - is redirected at the service seam instead
(`RemoveAll<IDbConnectionFactory>` + the real `SqliteConnectionFactory` and
`DatabaseInitializer` pointed at the temp file). A sentinel test
(`LotteryApiFactoryTests`) asserts the API actually wrote the temp database.
**Lesson:** when overriding test-host config, know which epoch each key is
read in - and put a sentinel test on the override itself. A silently ignored
override is the worst kind of green: these tests ran against a freshly seeded
*default* database with identical data, so everything but four tests passed
while testing the wrong thing.

**Postscript: the same trap, found again at merge time.** A parallel branch
built its own `WebApplicationFactory` for the same API in the same week, with
the database override supplied purely through `ConfigureAppConfiguration` -
and every one of its tests was green. After merging the two suites, a stray
`lottery.db` in the test bin gave it away: that factory's override had been
silently ignored all along, every test class had been sharing one
default-path database, and the per-factory "throwaway file" cleanup was
deleting a file that never existed. The service-seam redirect plus the
sentinel test now guard the merged factory. Exactly as lesson 28 found in CI:
knowing about a trap is not the same as having removed it from every place it
exists - and a green suite is no evidence either way, which is what makes the
sentinel worth its two lines.

## 32. The spoofing test failed - and falsified the comment it was written from

**Symptom:** a test written straight from the code comment - "the
X-Forwarded-For header cannot be forged to dodge the rate limit" - failed:
six requests each claiming a different forged address all returned 200 under
a permit of two. The forged header was being honored, one partition per lie.

**Cause:** clearing `KnownProxies`/`KnownIPNetworks` does not tighten trust -
when **both lists are empty, ASP.NET skips the proxy trust check entirely**
and accepts forwarded headers from any direct peer. The comment's safety
claim actually rests on two other things combined: `ForwardLimit = 1` (only
the rightmost entry is consumed) and the App Service front end appending the
genuine client address as that rightmost entry. Behind the platform the
invariant holds; hit directly (TestServer, or Kestrel exposed without a front
end), the rightmost entry is attacker-controlled.

**Later correction:** it rests on a third thing, a single pass. The host switch
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` adds the framework's own pass, and
with the app's as well, two entries were consumed and the second was the
caller's. See F9 in the [security posture](SECURITY-POSTURE.md).

**Fix:** no production change - the deployed topology always has the front
end in the path. The tests now pin the real mechanism from both directions:
varying attacker-*prepended* entries with a fixed rightmost entry must all
land in one partition and trip the limit, and distinct rightmost entries get
independent budgets. (Both use a pigeonhole burst - `2 x permit + 2` requests
- so a fixed-window boundary crossing can never turn them flaky.)
**Lesson:** a test that fails against your expectation can be the most
valuable one in the batch - this one replaced a plausible-but-wrong mental
model ("cleared list = trust no one") with the actual mechanism, which is now
executable documentation. Verify what a security-relevant setting *does*, not
what its shape suggests; and if a hardening claim lives only in a comment,
it is unverified until a test tries to break it.

## 33. The audit gate went red on main, and every PR inherited the failure

**Found:** a workflow-only pull request (#168, a CI fix touching nothing but
`dependabot-auto-merge.yml`) failed `Angular build + specs`. A change that
cannot affect the Angular build failing the Angular build is the tell that
the failure belongs to the base branch, not the PR — the same shape as the
container-scan outages in ToDoApp, arriving through a different gate.

**Cause:** `npm audit --audit-level=moderate` runs as a build step in
`lottery-web`, and two high-severity advisories had been published upstream
against the committed lock file since the last green run: `brace-expansion`
(three DoS advisories — quadratic expansion and uncontrolled recursion:
GHSA-q2hr-2g5m-vwhr, GHSA-qhr7-859c-m2p7, GHSA-6j4f-fj2g-mc7p) and
`engine.io` (Socket.IO protocol-revision-mismatch DoS: GHSA-2gc4-cqfq-p2gv).
Nothing in the repository changed; the world did. An audit gate pinned to a
lock file goes red on its own schedule, and from that moment every pull
request fails a check it did not cause and cannot clear.

**Fix:** `npm audit fix` in `lottery-web` — both had non-major fixes
available — committed as its own PR (#169, lock file only, 0 vulnerabilities
after). The blocked PR went green on rebase with no further change.

**Lesson:** when a PR fails a check it cannot have influenced, check the
base branch before reading one line of the diff — the failure was never
yours to debug. And an advisory-driven gate needs the fix landed as its own
smallest possible change, so every queued PR unblocks by rebase instead of
each one absorbing an unrelated lock-file edit.

## 34. A partial feed row threw the one exception type nobody listed

`SocrataWinningNumbersFeed.ToDraw` read Powerball's special ball as
`numbers[5]` after slicing `numbers[..5]`. The feed publishes partial rows in
the minutes after a drawing - this file already carried a comment saying so -
and a row short of its sixth number passes the slice and throws
**`IndexOutOfRangeException`** on the index.

That type is not an `ArgumentException`. It derives from `SystemException`, so
it escaped this class's own catch filter (`JsonException or FormatException or
ArgumentException`) - the filter that exists precisely to convert a short row
into a reported feed error - and then escaped `RefreshGame`'s filter too,
breaking that class's documented promise that *feed failures are reported,
never thrown*. The refresh aborted before the jackpot step, so a partial row
stopped the jackpot updating as well, and the error surfaced generically
instead of naming the feed.

**What makes it worth a numbered entry:** this is the third time a feed has
thrown a type the filter did not match (see #30, and the `ArgumentException`
note in the file itself). Twice the fix was to add the missing type to the
list. The list is the wrong place to fix it - every entry is a guess about what
the next payload will do.

**Fix:** `ToDraw` now checks `numbers.Length` against what the dataset is
supposed to carry *before* anything indexes it, and throws
`InvalidOperationException` naming the shape: "carries 5 number(s), expected
6." The exception type stops being load-bearing. `IndexOutOfRangeException` was
added to the filter as well, explicitly as a backstop rather than the guard, so
a future edit that reintroduces a bare index degrades instead of escaping.

**How it was found:** not by reading the file - the comment above the bug reads
as though the case is handled. It came from asking one question of every
catch filter in the solution: *which exception types can this expression
actually throw, and is each one in the list?* `numbers[5]` answers
`IndexOutOfRangeException`, and the list did not say it.

**Prevention:** four tests covering short, long, and mixed batches, three of
which fail against the previous code. The fourth (a short Mega Millions row)
passed before the fix and is kept as a guard rather than a regression test -
it already worked, because `[..5]` throws `ArgumentOutOfRangeException`, which
*is* an `ArgumentException`. That asymmetry is the whole bug in one sentence.

## 35. Three ways to show one game's answers under the other game's heading

The ticket checker's game `<select>` was never disabled, while Generate and
Check both were. Switching games mid-request was therefore ordinary, and three
separate awaited results were applied without checking whether the context they
were requested in still existed:

| Path | What landed |
|---|---|
| `check()` | Powerball matches set into `results` under a Mega Millions heading |
| `generate()` | tickets replaced with picks drawn from the other game's matrix |
| `loadEra()` | the wrong game's bounds - 69/26 against 70/24 - then validating tickets |

`loadEra` was the quiet one. It had no guard of any kind, so two quick switches
left whichever request answered *last* in charge, and that need not be the
current game.

**Fix:** one `contextEpoch` on the store, bumped by `setGame`, captured before
each await and compared before anything is applied. One counter rather than
three, because what is being cancelled is the context, not the request - any
game change invalidates all of them. The select is also disabled while busy,
but that is the courtesy; the epoch is the invariant, and it does not depend on
a template keeping a binding.

**Prevention:** three specs driving a deliberately deferred fake API. The era
one releases its answers **newest-first**, because releasing them in order lets
last-write-wins be correct by accident - the test would have passed against the
unfixed store and proved nothing. All three fail without the epoch.

## 36. A host setting doubled the middleware and reopened the rate limit

**Symptom:** with `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, six requests that
differed only in a made-up `X-Forwarded-For` entry all returned 200 under a
permit of two. The spoofing tests from lesson 32 were green throughout.

**Cause:** the framework and the app each ran the forwarded-headers middleware.
The code was correct on its own; a setting outside the repository changed what
it did. The tests only ever booted the host with that setting absent.

**Fix:** the app adds its pass only when the host has not. Details and evidence:
[R1 in the security posture](SECURITY-POSTURE.md#r1---the-rate-limit-could-be-bypassed-with-a-forged-header).
**Lesson:** when the host can change how a security control behaves, test the
control with the setting on, off and absent. `ForwardedHeadersTests` does.

## 37. The alerts page and the package audits disagreed

**Symptom:** a clean build failed on a high-severity NuGet advisory that
GitHub's alerts did not show. On the web side, `npm audit` reported `ws` and
`semver` in addition to the packages Dependabot had flagged.

**Fix:** patched versions in both trees - see
[R2 and R3](SECURITY-POSTURE.md#r2---a-vulnerable-nuget-package-ghsa-jhxf-6qff-p2jg).
**Lesson:** "no open alerts" is one source's answer, not proof. Run the package
managers' own audits as well, and leave them able to fail the build.

## 38. CI passed and the web deployment failed on the same lock file

**Symptom:** the web deployment after #223 stopped at `npm ci` with `Missing:
chokidar@6.0.1 from lock file`. Every check on the pull request had passed. The
live site kept its previous version.

**Cause:** `ci-frontend.yml` installs npm 12, but `deploy-web.yml` used the
npm 10 that comes with Node 22, and npm 10 rejects this lock file. The lock file
from before #223 fails the same way, so that change did not cause it.

**Fix:** `deploy-web.yml` installs the same npm version as CI (#224), and the
deployment then succeeded.
**Lesson:** a deployment that builds must use the same tool versions as CI.
Change the npm version in both workflows together.

## 39. The deploy gate tested the version being replaced

**Symptom:** the first API deployment after #226 failed the smoke test:
`/internal/refresh` answered 500 twice, while 31 checks passed. A re-run of the
same commit passed.

**Cause:** App Service keeps the previous process serving until the new one has
warmed up. The log shows `BadImageFormatException` at 05:52:46 and the new
container listening only at 05:53:01, so the old process was running over files
that had already been replaced. The re-run also finished its checks before its own
container started. Waiting for `/healthz` did not help, because the old process is
healthy too. The package update in #226 was not involved.

**Fix:** every deployment compiles in its own build id, `GET /` reports it, and the
smoke test waits for that id. If it never appears, the deployment fails.
**Lesson:** a deploy gate must first prove which version it is talking to. Without
that it can fail a good deployment and, worse, pass a bad one.
