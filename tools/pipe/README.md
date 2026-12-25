# pipe: the engine of Kiln's build and checks

`pipe` runs a graph of steps on the machine it is started on. A step has declared inputs, a command, outputs and needs.
Python 3.12, standard library only, Linux, git. No service, no database. This page is the contract that every script,
catalogue file and later part of the pipeline builds on. Tests hold it: `pipe run pipe-tests`, or in `tools/pipe`:
`python3 -m unittest tests.test_graph` (one file; without a file name: all).

```
pipe plan   TARGET              what would run and why, forecast, everything missing; builds and changes nothing
pipe run    TARGET [--here] [--fresh] [--keep-going] [--only STEP]     the same command again resumes
pipe check  [ID…] [--full|--release|--tier T] [--base COMMIT] [--plan]     without an ID: what your changes touch
pipe fix    ID… [--patch FILE]  makes the generated files a check compares, in the working tree
pipe status [RUN] [--json]      the answer in the first line; red steps, what runs, what waits
pipe why    STEP [RUN]          key, inputs, and which input changed since the last result
pipe log    STEP [RUN]
pipe accept STEP --reason "…"   a person decides an UNSURE step of the last run

pipe work   TARGET --post DIR   take steps of a run whose engine is on another machine      (these three are started by the door,
pipe hold   --post DIR --unit NAME -- run TARGET …   a run that outlives this connection     see "Several machines")
pipe talk   DIR                 between a post box and the door
```
A TARGET is a `[target.x]`, a step, or an entry with `discover` (all its steps). For all that start steps: `--input NAME=DIR` gives a folder outside
the repository, `--cores N` and `--ram-gb N` limit the engine, `--has TAG` says what this machine offers. Without them the engine takes the
share of the job it runs in: `PIPE_CORES`, else `CMAKE_BUILD_PARALLEL_LEVEL`, and never more than its control group allows; else the whole
machine. `--anew STEP` takes that step's result from no store. `--ahead` leaves only what is built without version, commit and date: what can be
made before the release's commit exists. `run --cold --post DIR` is the proof from nothing, `plan --machines N --json` the forecast for 1 to N
machines. `lab`, `get`, `go`, `undo` and `prove` answer "not built yet" (exit 4).

`pipe check` compares the working tree, new files included, with the commit where the branch left `origin/main` (else `main`, or
`--base`). A check is touched when a file of its `src` differs or went, when its entry differs, or when something it depends on
is touched. The tiers hold each other: `edit` < `merge` < `full` < `nightly`; `release` stands alone and needs `--input release=DIR`.
Touched checks of the nightly tier are named, not run. `--plan` lists every check there is, by what happens to it.

`pipe fix ID` runs the check's `fix` command as a build step, so it sees what the check sees and never the working tree, and then copies
the files it made to their places; files that match `fixes` and are no longer made are removed. `--patch FILE` writes a patch
for `git apply` instead, for a run on another machine. It is the one build step that does not run in the build image: so it works in any
checkout, with the tools that the check itself needs.

Folders: store `~/kiln-store` (`PIPE_STORE`), runs `~/kiln-runs` (`PIPE_RUNS`). Machine name and class in results:
`PIPE_MACHINE` (else the host name), `PIPE_CLASS` (else cores and memory, `16c64g`).

## A step, start to end

In `pipeline/steps.toml` (or a check in `pipeline/checks/<area>.toml`, as `[check.count-lines]` without `kind`):
```toml
[step.make-list]
run  = "pipeline/run/make-list.sh docs"
src  = ["docs/**/*.md", "!docs/drafts/**"]       # everything it reads; the script itself always counts
kind = "build"
out  = ["list.txt"]
why  = "the list of all pages"

[step.count-lines]
run  = "pipeline/run/count-lines.sh"
deps = ["make-list"]
kind = "check"
why  = "the list of pages is not empty"
```
`pipeline/run/make-list.sh`, executable (`git update-index --chmod=+x`), and `pipeline/run/count-lines.sh`:
```bash
#!/usr/bin/env bash
set -euo pipefail
find "$1" -name '*.md' | sort > "$PIPE_OUT/list.txt"       # it starts in $PIPE_SRC
```
```bash
#!/usr/bin/env bash
set -euo pipefail
n=$(wc -l < "$PIPE_DEP/make-list/list.txt")
echo "{\"tests\": {\"run\": $n, \"skipped\": 0}}" > "$PIPE_REPORT"       # 0 of them: UNSURE, not green
```
`pipe plan count-lines`, then `pipe run count-lines`. If it is red: `pipe log count-lines`.

## Formats

Every file carries its format number: `schema = 1` in TOML, `"schema": 1` in JSON, one line `1` in the store's `format`.
A file with another number is refused, never guessed. The numbers are in `formats.py`.

### A step: `pipeline/steps.toml` (`[step.NAME]`) and `pipeline/checks/*.toml` (`[check.NAME]`)

Both tables take the same fields. An unknown field, table or option ends the command (exit 4).

| Field | Meaning | If left out |
|---|---|---|
| `run` | script in the repository (executable file) and its arguments; `{name} {path} {dir} {shard}` with `discover` | must be there |
| `why` | one line: what it makes or proves. For a check it is the text of its PASS/FAIL line | must be there |
| `kind` | `build` `pack` `check` `lab` `effect` `fetch` | `check` in a `[check]` table, else must be there |
| `src` | patterns of the files it reads. `*` stays inside a folder, `**` crosses folders, `!x` takes files out, `NAME:x` is a file of the input folder NAME. A pattern without a file is an error, also when `!` took its last one | `[]` |
| `deps` | steps whose outputs it reads (an entry with `discover` = all its steps). `STEP:bin/{name}/**` takes only the outputs that match: only they are laid out and count in the key; a pattern without a file is `BROKEN` | `[]` |
| `out` | patterns of the outputs it leaves in `$PIPE_OUT`. Others are refused, a pattern without a file is refused | `[]` |
| `discover` | patterns; one step `ENTRY/NAME` per file found; finding none is an error. The file counts as read, also when a `!` pattern in `src` leaves out the others of its kind | |
| `name` | `stem` (file name without its ending) or `path` (all of it, `/` allowed) | `stem` |
| `reads` | more patterns, or the name of a file beside the hit that holds `schema = 1` and `reads = […]`, and `deps = […]` if the hit needs more than the entry names | |
| `split`, `shards` | `class` `file` or `spec` with `shards = 4`: four steps `ENTRY/NAME@1of4`… that run side by side, see "Shards". `project` and `none`: one step, `{shard}` is `all` | `none` |
| `needs` | what the machine must offer: a program on PATH or a tag given with `--has`. `pc` only for `effect`. Name compilers and the like here if the step is not sealed: its key knows a program outside the system's packages only by this | `[]` |
| `env` | names of environment values it may see; they are in the key | `[]` |
| `stamp` | `true`: it sees version, commit and date. Only steps that `[settings] stamped` names | `false` |
| `net`, `sha256` | `net = true` only for `fetch`, and each fetch names the SHA-256 of what it brings | `false` |
| `verify` | reads the outside world back; every `effect` has one | |
| `cache` | names of folders that stay on this machine from run to run, writable; not in the key | `[]` |
| `cores` | the most it can use: a hint | 1 |
| `ram_gb` | hard limit: the step is ended when it uses more | 2 |
| `limit_s` | hard limit | 600; build, pack, fetch 3600 |
| `est_s` | until results are known | 10 |
| `tier` `class` `owner` `protects` | `edit merge full release nightly`; `pure timing network device release`; free text. Every entry of `pipeline/checks` has all four. A `timing` step measures time: it runs with nothing beside it, after everything that can run without it | |
| `fix`, `fixes` | the command that makes the generated files this check compares, and their patterns (repository paths) | |
| `covers` | files that look like a test, or tools with `--check`, that this entry runs besides what it discovers and names | `[]` |

Other tables of `steps.toml`: `[settings]` with `unnamed_paths = "fail"|"off"` (a repository path that no step names makes
`plan` fail), `stamped = [patterns of step names]` and `shared_caches = [names]`: caches that travel to other machines, only for those whose
files are written once under a name that says what is in them (ccache, sccache); `[unused]` with `"pattern" = "why no step needs it"`;
`[input.NAME] why = "…"`, a folder given with `--input`; `[target.NAME] why = "…"`, `steps = […]`.

### What a step sees

It starts in `$PIPE_SRC` with a clean environment: `PATH`, `LANG=C.UTF-8`, `TZ=UTC`, an empty `HOME` and `TMPDIR`, the names in
`env`, and what follows. Inputs are read only (files 444 or 555): a step that writes into one all the same is `BROKEN`, and the run ends, since
other steps read the same file. The files of an input folder are copies, so the folder itself is out of its reach.

| | |
|---|---|
| `PIPE_SRC` | exactly its declared files (sealed: `/k/src`), read only |
| `PIPE_DEP` | `$PIPE_DEP/<step>/…`, the outputs of each dependency (`/k/dep`), read only |
| `PIPE_IN` | `$PIPE_IN/<NAME>/…`, its declared files of an input folder (`/k/in`), read only |
| `PIPE_OUT` | empty, for its outputs (`/k/out`): files, and links that stay inside it. `PIPE_OUT_PATTERNS`: the patterns of its `out`, one on a line |
| `PIPE_CACHE` | `$PIPE_CACHE/<name>/` (`/k/cache`) |
| `PIPE_REPORT` | a file it may write, see below |
| `PIPE_CORES` `PIPE_RAM_GB` | its share. `CMAKE_BUILD_PARALLEL_LEVEL` and `CARGO_BUILD_JOBS` are set from it |
| `PIPE_MARK` | different for every try; everything the step starts can be found by it. Not in a sealed step: its container has the label `kiln.run` |
| `PIPE_STEP` | its name; with `stamp`: `PIPE_VERSION`, `PIPE_COMMIT`, `PIPE_DATE` (seconds since 1970) |

Exit 0 is PASS, everything else FAIL. A step that knows better writes `$PIPE_REPORT`, a JSON object with any of `verdict`,
`message`, `tests`, `findings`, `facts`, `controls`, `parts`, `health`, `evidence`. A report can make an exit 0 worse and can turn a
nonzero exit into `UNSURE`, `INFRA` or `BROKEN`, never into `PASS`. `tests.run` counts what really ran, without the skipped ones: 0 makes an
exit 0 `UNSURE`, since a check that ran nothing proves nothing. If that is in order (a suite that skips itself where it cannot run), the report says
`"verdict": "PASS"` itself; then the step is green and `status` names it. Nothing is ever read out of a log.
When a step ends, everything it started is ended too (a sealed step that exits 0 and leaves something at work is `BROKEN`): also what called `setsid` or lost its parent. Each step runs in a systemd scope of its own
where systemd gives one (`PIPE_SCOPES=none` switches that off; `PIPE_SCOPE_NAME` is the beginning of the scopes' names), else below a watcher
that orphans fall back to. In a scope that holds for everything; without one, a process that clears its environment is found as long as the
engine or one of the step's two watcher processes lives.

### Shards

`split = "class"` with `shards = 4` makes of each project the steps `ENTRY/NAME@1of4` to `@4of4`, and `ENTRY/NAME`, which starts nothing:
the engine adds the shards up there. Every shard's script finds out all units (classes, files, specs) of the project and runs its
own: `tools/pipe/shards.py {shard} "$PIPE_DEP/.times.json" <units` prints them (Python: `shards.pick`; both need `formats.py` beside it).
`.times.json` holds the last known seconds of each unit, from the last green `ENTRY/NAME`; the times are in the shard's key.
A shard reports `"tests":{"run":9,"skipped":0,"units":{"A":[3,1.2]},"whole":{"A":3,"B":6}}`: what it ran (cases, seconds) and all cases there are.
`ENTRY/NAME` is `BROKEN` when a unit ran in no shard or in two, ran fewer cases than there are, or when two shards see another whole.

### The key

SHA-256 of this canonical JSON (sorted keys, no spaces, UTF-8), which is itself kept in the store under that hash:
```json
{"schema":1,"step":"…","run":["…"],"script":["pipeline/run/x.sh","100755","<git blob id>"],"out":["…"],
 "src":[["path","mode","<git blob id>"]],"inputs":{"release":[["path","mode","<sha256>"]]},"deps":{"native":"<output digest>"},
 "image":"<digest>","env":{"NAME":"value or null"},"sha256":null,"stamp":null}
```
A dependency counts with the digest of its **output**, or of the part the step takes. `cores`, `ram_gb`, `limit_s`, `cache`, `why` and the like are not in it.
So the same bytes have to come out of any number of cores and of an empty cache (`pipeline/image/README.md`, "In a step"). How the engine and the
seal start a step is not in it either: whoever changes something there that a step can notice raises `KEY_SCHEMA` in `formats.py`.
`build` and `pack` steps run in the build image (`seal.py`, `pipeline/image/README.md`), and `image` is its digest; `PIPE_SEAL=none` runs them
outside it, and then no `effect` of the run gives out what they made (`INFRA`). A shard's key also holds `"times"`. A step that runs outside the image has `image = "unsealed"`; a build or pack step has `unsealed:<machine>:<12 digits>` there, so its result is
never taken on another machine, nor after this one's PATH, system packages or a program in its `needs` changed.

A dirty tree counts with its new files, as git sees them: `.gitignore` holds, and so does `.git/info/exclude` (a new file named there is
unseen). Files marked assume-unchanged or skip-worktree count. The bytes are the work tree's; where git changes them on checkout (`eol=crlf`,
`ident`), that is part of the mode. Refused: git filters (LFS), and links that lead out of the repository or an input folder.
A submodule is named by its own path without a pattern below it, and counts with its commit: all of its files are in the view. It must be checked
out (else `INFRA`) and without changes (else `BROKEN`).

### A result: `rec/<step>/<key>.json` in the store
```json
{"schema":1,"step":"…","key":"…","verdict":"FAIL","exit":1,"commit":"…","tree":"…","dirty":false,"machine":"…","class":"…",
 "image":"…","seal":"docker","began":"2026-12-25T01:35:49Z","wall_s":41.2,"cpu_s":55.0,"peak_mb":1820,
 "outputs":[{"path":"…","mode":"644","sha256":"…","size":88211}],"digest":"…",
 "tests":{"run":412,"skipped":3,"why":{"no client exe":3}},"findings":[{"test":"…","file":"…","line":88,"message":"…"}],
 "log":"sha256:…","again":"pipe run …","reused_from":null,"tries":[]}
```
`exit` is null when the step never started or did not end by itself. `seal` is `docker` or `none`. `tests` may be null. A finding always has `message`.
`tries` holds the earlier tries of the same run: `{verdict, exit, began, wall_s, peak_mb, ram_gb, view, message, log}`.
`digest` is the SHA-256 of the outputs' `[path, mode, sha256]` lines as canonical JSON. Labs add `facts controls parts health evidence`.

| Verdict | Exit | Meaning | |
|---|---|---|---|
| `PASS` | 0 | it ran and held | |
| `FAIL` | 1 | the thing under test is wrong: a red test, a crash, longer than `limit_s` | runs once more, alone |
| `UNSURE` | 2 | no answer: not set up, or red and then green | `pipe accept` |
| `INFRA` | 3 | machine, disk, memory limit, network | again by itself, at most twice; after a memory limit with 1.5 times the memory |
| `BROKEN` | 4 | the step itself is wrong: bad file, unknown option, an undeclared input, an output that is not declared | no second try |
| `STOPPED` | 5 | somebody stopped it | not a result |

The command ends with the exit of the worst step, in this order: STOPPED, FAIL, BROKEN, INFRA, UNSURE, PASS.
The second run of a red step sees the whole repository. Green there and red again with its declared files means that an
input is missing in `src`: `BROKEN`. Green both times: `UNSURE`, and its `findings` name what was red the first time. Red again: `FAIL`.
A red try is never forgotten: red and then `UNSURE` or `INFRA` is `FAIL`, and it counts after the run was stopped or killed too. A new run that
is green where the last result for the same inputs was red is `PASS`, with "red before with the same inputs" among its findings and in `status`.
A red step whose name begins with `gate-` stops the run, unless `--keep-going`.

### The store and a run
```
store/  format  blob/<aa>/<sha256>  rec/<step>/<key>.json  part/<name>/<digest>/  cache/<name>/<image>/  tmp/  lock/  cap
run/    plan.json  journal.jsonl  lock  alive  accept.jsonl  steps/<step, "/" as "~">/{log.txt,result.json,tries.json}
```
`log.txt` is the newest try's and grows while it runs. `tries.json` is there while a step waits for another try. `alive` is locked while anything
of a step may live.

After a run the store is tidied: the blobs unused for longest go while all of them are over 60 GB (or the number in `cap`), a cache goes as a
whole when no step used it for two weeks, or the one unused for longest while all are over 40 GB. What was used in the last day stays.
`part/` belongs to the labs.

`PIPE_TRUST=release`, set by the door for a release, uses `rec.release/` and `cache.release/`: a release takes only results that releases
made. Every other run may read those too, and writes beside them. The blobs are one set, since each is checked by its hash.

Everything is written under a temporary name, synced and renamed. A blob's hash is checked on every read; a damaged one is a
miss. `build`, `pack` and `fetch` results are taken from the store; `check`, `lab` and `effect` always run, an old result is only
shown. `--fresh` takes nothing from the store and gives each step empty object caches, in the run's folder.
The step with the longest way behind it starts first. One that does not fit lets smaller ones pass for 10 seconds; then what runs has to
end for it. The same command again while a run is unfinished goes on with that run, and what ended in it stays ended.

Journal lines: `{"schema":1,"t":"2026-12-25T01:35:49.123Z","ev":"…", …}`. The last line may be torn; a reader skips it.

| `ev` | More fields |
|---|---|
| `begin` | `run target commit tree dirty machine class pid cores ram_gb` (again on every resume) |
| `start` | `step key try cores ram_gb view` (`declared` or `whole`) |
| `end` | `step key verdict wall_s message` (only the final verdict of a step) |
| `again` | `step verdict message` (a try that another one follows) |
| `take` | `step key from` (a stored result) |
| `skip` | `step because` (steps that did not pass) |
| `accept` | `step key reason by` |
| `done` | `verdict exit wall_s` |
| `helper` | `name state cores ram_gb message` (`joined` or `gone`) |
| `send` | `step to` (after `start`: it runs on that helper) |
| `wait` | `step for` (an effect waits for the machine that runs them) |
| `cold` | `step answer message` (`same` `alike` `different` `unknown`, against the release) |

## Several machines

One machine is always enough. With `--post DIR` a run has a **door**: a program on a machine of ours that keeps the bucket's key, picks
machines, and is not part of this repository. Engine and door only exchange files in the post box DIR (`post.py`), which `pipe talk`
carries over any connection. The connection, the door and every helper may go away at any time; the run goes on with what is left.

- **The shared store** (`shared.py`) is an S3 bucket: `blob/ rec/ pack/ incoming/`. A machine never has a key. It asks for addresses that
  are signed for one object and a short time: reading a named blob, or writing `incoming/<run>/<sha256>`. The door checks the hash,
  copies into place and writes the record. Every read is hashed again here; a wrong blob is a miss, an alarm, and the door is told.
  A result is taken on another machine only if its step ran in the image (or is a `fetch`, whose file must have the SHA-256 the step names).
  What comes from there or from a helper is checked before it is laid out: plain paths inside the folder, no link out of it, the sizes that were said,
  and never more than the disk has room for.
- **The build image** (`saved.py`): a machine without it takes it from the shared store (`docker save | zstd`, its SHA-256 checked before
  `docker load`); then `image.py build` compares what Docker has with `built.toml`, and builds it if it is another one or none.
- **Helpers** (`far.py`, `work.py`): `pipe work TARGET` on another machine with the same commit. For a `pipe check` the target is `check:full`,
  another tier, or `check:ID+ID`. It gets a step when there is no room for it at home, or
  when home does not offer what it needs. Never: steps with input folders or `class = "timing"`, second tries of red steps, unsealed builds. It works out the
  key itself and refuses another one. Silent for 60 s (`PIPE_HELPER_SILENT_S`): given up, its steps run at home, which counts as no try.
  Without a word from the run for 300 s (`PIPE_HOME_SILENT_S`) it ends itself. A step whose machine or job is being ended under it gave no answer:
  it is not red. The folder of a killed helper goes when the next `pipe work` or
  `pipe hold` starts on that machine; post boxes, checkouts and scratch folders of dead engines go after 14 days.
- **Effects** run on the helper with `--kinds effect --has pc`. Until it is there they wait, at most two hours (`PIPE_PC_WAIT_S`); then `INFRA`, and the same
  command goes on later. If that machine is started anew in the middle of an effect, the effect is run again: **an effect must stand being
  repeated, and first read back what is there.** The same machine does a step only once at a time, and an effect that was green there not again,
  also when a run that was moved asks a second time.
- **`pipe hold`** gives the engine a checkout and a systemd unit of its own and waits. It can be started again and finds the engine;
  an engine that died without an answer is started again, at most three times in all. Its own exit is 0 once there is an answer.
  A unit that everybody forgot ends after 8 hours (`PIPE_UNIT_MAX_S`), as if it was stopped.
- **The machine of a run is lost**: the same command on another one, with the same door, goes on. Builds come from the shared store. The door
  tells what was found before (`before`): a red or unsure step keeps its answer, a red try still counts, an effect that happened is not done
  again; checks that passed run once more. A step that was red in an earlier run with the same inputs says so.
- **The cold proof**: an empty store, no effects (their results are taken from the release), then every output is held against the release's:
  bytes first, then `tools/release/lib/compare_release.py`. One `different` makes the run `FAIL`.

The post box: `out/<n>.json` to the door, kept until it says `ack`; `in/<n>.json` from it; `door` (its time: when the door was last heard;
over 20 s ago means away; an engine waits up to 30 s for its first word), `lock`, `pipe`, `run`, `end.json`. Every message has `"schema": 1`. `pipe talk` writes and reads one JSON object a line:

| To the door | |
|---|---|
| `{"mail": n, "message": {…}}` | a message; answer `{"ack": n}`, to a question only after its answer: a door that dies before is asked again |
| `{"plan": {…}, "folder": "…"}`, `{"journal": bytes, "text": "…"}`, `{"result": {…}, "log": "…"}` | the run, as it goes; `--begin BYTES` goes on where an earlier connection ended |
| `{"engine": "works" or "none", "end": {"exit": 1, "error": "…"}}`, `{"beat": 1}` | |

| Message | Answer or effect |
|---|---|
| `{"ask": "find", "id", "step", "key"}` | `{"re": id, "record": {…} or null}`: only if every blob of it is there |
| `{"ask": "get", "id", "blobs": [sha]}` | `{"get": {sha: address or null}}` |
| `{"ask": "put", "id", "blobs": [[sha, size]]}` | `{"put": {sha: {"url", "headers"} or null}}`; null: it is there already |
| `{"ask": "keep", "id", "blobs": [[sha, size]], "record", "pack"}` | `{"kept": [sha], "refused": {sha: why}}` |
| `{"ask": "packs", "id", "name", "image"}` | `{"packs": [{"sha256", "size"}]}` |
| `{"ask": "times", "id", "steps", "class"}` | `{"times": {step: seconds}}` |
| `{"ask": "made", "id", "steps"}` | `{"made": {step: the result the release used}}` |
| `{"ask": "before", "id"}` | `{"results": [result], "events": [journal line], "red": [result]}`: what this run found on machines it is no longer on, and red results of earlier runs. A door that has something to tell takes no green end from an engine that never asked |
| `{"ask": "accepts", "id"}` | `{"accepts": [a line of accept.jsonl]}`: what a person accepted in this run before |
| from the door: `{"accept": {…}}`, `{"stop": 1}` | the same, while the engine works; the engine ends what runs and ends itself (`STOPPED`) |
| `{"damaged": sha}` | the door removes that blob and the records that name it |
| `{"to": helper, "do" or "beat" or "stop": …}` | goes to that helper's post box without `to` |
| from a helper: `beat` (every 2 s, with the steps it has), `ended`, `refused`, `bye` | goes to the run's post box with `"from": helper`, which the door adds |

Any answer may be `{"re": id, "no": "why"}`: then the engine does without.

### No check is forgotten

`complete.py` (the entry `catalogue`) fails when a file that looks like a test, or a tool that takes `--check`, belongs to no entry
of `pipeline/checks`. It belongs to one that discovers it, names it in `run` or `covers`, or whose scripts name it. The rest stands in
`pipeline/checks/not-a-check.toml`: `schema = 1`, `[files]`, `"pattern" = "the reason, a sentence"`. A line there that matches nothing,
or a file that an entry discovers or names, is a finding too; a script that only names such a file does not count.

## The functions others call
```python
graph.load(tree, inputs) -> Graph            # inputs: {name: keys.Folder}. Graph.steps[name] is a Step; graph.parse/expand take plain texts and paths
keys.Tree.of(repo) ; tree.read(path)         # commit, tree id, dirty, files {path: (mode, blob)}
store.Store(root).put_file(path) .put_bytes(data) .get(sha) .read(sha) .put_result(r) .result(step, key) .last(step) .lay_out(result, folder)
formats.new_result(step=…, key=…, verdict=…, …) ; formats.check_result(r) ; formats.Journal(path).write(ev, **fields)
execute.run_step(step, view, out, limits) -> Ended      # starts a step that is not sealed
seal.Seal(tree.files).run_step(step, view, out, limits) -> Ended      # starts one that is, in the build image
```
`seal.Seal` refuses `limits.net`: only a `fetch` has a network, and it is never sealed. `view` has `src`, `dep`, `inputs` (folders); `limits` has `cores ram_gb limit_s env caches log tmp home report stop net alive`; `Ended` says how it
ended and what it used. Whatever starts the step holds a shared `flock` on the file `limits.alive` (if there is one) until nothing of the step lives.
See `execute.py`.
