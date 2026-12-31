---
name: architecture-review
description: Review and improve the architecture of HelixToolkit Nex - package layering, backend abstraction, ownership and lifetimes, process-wide state, frame and threading model, render-graph contracts, extensibility and public API. Use for "review the architecture of X", "is this the right design", "how should we restructure Y", or to carry out an approved architecture improvement. For a PR or branch diff use review-pr instead.
---

# Architecture review — HelixToolkit Nex

Judge the **structure** of the engine: where responsibilities live, what depends on what, who owns
what, and what a likely change would cost. `review-pr` hunts for bugs in a diff; this skill looks at
the code as it stands. If you find a plain bug on the way, report it in one line under "Other".

## 1. Pick the mode

| Mode | When | Edits files? |
|------|------|--------------|
| **Review** (default) | "review", "assess", "what is wrong with", or anything unclear | No |
| **Design** | A proposed feature or restructuring needs a design | No |
| **Improve** | The caller names a specific finding or change and asks for it to be made | Yes |

"Review and suggest improvements" is Review mode. Never go from Review to Improve on your own.

## 2. Set the scope

- Named package, subsystem or question: cover it, its direct dependencies and its direct callers.
- Whole engine: run the measurements in section 3, then go deep on the **three** areas with the
  strongest evidence. List what you did not examine. A shallow pass over every package is not useful.

Read `Agent.md` first, then the `README.md` of every package in scope. They state the intended
design. Check them against the code: where the two disagree, that is itself a finding, and you
must say which side looks right.

## 3. Measure before judging

Derive the current structure from the code. Do not rely on this file or a README for facts that
change. Run from `Source/HelixToolkit-Nex`, and exclude `bin/`, `obj/`, generated code and, unless
they are the subject, `*.Tests` and `Samples/`.

- **Dependency graph:** `ProjectReference` and `PackageReference` in each `*.csproj`. Check that each
  reference is actually used, and look at what it pulls in transitively.
- **Friend assemblies:** `InternalsVisibleTo` in both `*.csproj` (`AssemblyAttribute` and
  `<InternalsVisibleTo>`) and `*.cs`. A non-test friend is a hidden dependency.
- **Backend leaks:** `Vortice.*` or `HelixToolkit.Nex.Graphics.Vulkan` used outside the backend and
  interop packages.
- **Process-wide state:** mutable `static` fields and static registries.
- **Usage:** callers and implementers of the type in question, including tests and samples.
- **History:** `git log` on the file for why it is shaped this way and how often it changes.

File length is a prompt to look, not a finding. `Matrix.cs` and `MeshBuilder.cs` are long and
cohesive.

## 4. What to examine

Use the lenses that fit the scope.

### 4.1 Layering and package boundaries
- References follow the layering in `Agent.md`. Look for concepts in the wrong layer even where the
  reference direction is legal, such as engine policy in `Rendering` or scene knowledge in `Graphics`.
- Optional or heavy dependencies stay out of core packages. The SkiaSharp and TIFF codec split is
  the model: a separate package that the app registers explicitly.
- Tests that must reference many upper packages point to a boundary problem below them.

### 4.2 Backend abstraction
- `IContext`, `ICommandBuffer` and the resource descs express GPU concepts, not Vulkan ones. Ask
  what a second backend would have to fake.
- `Graphics.Mock` can implement the interface honestly. If higher layers cannot be tested on it, the
  abstraction is missing something.
- Interop and UI hosts use Vulkan directly by design (external memory, semaphores). Check that this
  stays contained and does not reach `Rendering` or `Engine`.

### 4.3 Ownership and lifetimes
- Every GPU resource has one clear owner and disposal order. `TextureRef` and `SamplerRef` are owned
  by their repository.
- Trace the full lifecycle: create, resize, hot reload, world removal, engine disposal, failed
  initialization.

### 4.4 Process-wide state
- For each static registry or cache: who writes it, when, is it ever cleared, and what happens with
  two engines, two worlds, or tests running in parallel?
- Known places to check: the material type registries, `PickingRegistry`, `ShaderCompiler.GlobalCache`,
  `ShaderSources`, the `Image` codec registry, and the world registry in `Scene/Node.cs`.
- Static type registration can be a sound choice. It is a finding only when you can show a
  collision, leak, ordering dependency or isolation failure.

### 4.5 Frame, threading and multi-viewport model
- State belongs to the right scope: engine, world (`WorldDataProvider`), viewport (`RenderContext`)
  or frame (ring buffers). Node fields holding per-viewport data break with several viewports.
- Thread ownership is explicit: `World` is single-threaded, repositories are thread-safe, and uploads
  are asynchronous. Look for contracts that exist only as comments.

### 4.6 Render graph and data flow
- Passes communicate through declared resources. Look for hidden ordering through shared fields,
  buffer side effects or registration order.
- Nodes can be disabled, replaced or added by an app without editing the engine.
- CPU and GPU layouts come from `@code_gen` GLSL structs, with no parallel hand-written copies.

### 4.7 Extensibility and duplication
- Walk through one realistic extension, such as a new material family, draw stream, post effect or
  texture codec, and list every file it touches. Many scattered edits are evidence of a missing seam.
- Compare parallel families (mesh, point, line, billboard). Unify only if they change for the same
  reasons. Similar-looking code that changes separately should stay separate.

### 4.8 Public API
- The common path is short and hard to misuse. Required call order is enforced or fails clearly.
- `public` types that no other package, sample or test uses may belong as `internal`.
- Errors are consistent: `ResultCode` for expected failures, exceptions for misuse.

### 4.9 Performance as a constraint
- The steady-state render path is zero-alloc and data-oriented. An improvement that adds per-draw
  virtual calls, allocations, boxing or pointer chasing needs a measured benefit to justify it.
- AOT compatibility is required: no reflection-based discovery or runtime code generation.

## 5. Test each finding

Keep a finding only if it passes all of these:

1. **Evidence:** you can cite `path:line` for the cause and for at least one consequence.
2. **Cost:** you can name a concrete scenario that hurts today, or a change on the roadmap or in the
   issue tracker that it blocks. "Violates SOLID" and "a future backend might" are not costs.
3. **Counter-case:** you looked for why it is this way (README, comments, git history) and the reason
   does not hold or no longer applies.
4. **Better option:** the proposed fix is cheaper than living with the problem, migration included.

Do not report formatting, naming, or patterns you would merely have chosen differently. Do not
propose a new abstraction with only one implementation unless it removes a demonstrated problem.
"The structure is sound here" is a useful result; do not invent findings to fill a list.

## 6. Improve mode

1. Restate the change, the packages affected and any public API break. If it turns out much larger
   or riskier than the caller described, stop and report that before editing.
2. Check `git status` first and leave unrelated local changes alone.
3. Cover the current behaviour with tests before moving it. Prefer `Graphics.Mock`; tag tests that
   need a device `TestCategory=GPURequired`.
4. Work in small steps that each build. Do not mix behaviour changes into a restructuring.
5. Never hand-edit generated structs. Edit the `@code_gen` GLSL or the generator.
6. Update all callers, including `Samples/` and the UI hosts, and the `README.md` of each package
   whose public API changed. Update `Agent.md` if the layering or a core concept changed.
7. Verify: build the solution, run the affected non-GPU tests
   (`dotnet test <csproj> --filter "TestCategory!=GPURequired"`), and run
   `dotnet format <slnx> --verify-no-changes`. For render-path changes, say that GPU tests and a
   visual check are still needed unless you ran them.
8. Do not commit or push unless the caller asks.

## 7. Output

**Review**

1. **Verdict** — two or three sentences: is the structure sound for its goals, and what matters most?
2. **Findings**, highest value first, at most seven. For each:
   - Title, with **impact** (high / medium / low), **effort** (S: under a day, M: days, L: weeks of
     developer work) and **breaking** (yes / no)
   - Evidence: `path:line` references
   - What it costs, as a concrete scenario
   - Recommendation, and the main trade-off or risk
3. **Order of work** — which to do first, what depends on what, and which to leave alone.
4. **Sound decisions** — structures that look odd but should be kept, with the reason.
5. **Coverage** — areas examined and not examined. **Other** — bugs or doc mismatches noticed.

**Design** — the problem and constraints, the recommended design with its types, owning packages and
data flow, the closest alternative and why it lost, the migration steps, and how to test it.

**Improve** — what changed and why, API breaks with before and after, the exact checks run with their
results, and anything left undone.

State clearly what you confirmed in code and what you inferred. Never claim a build, test or
measurement you did not run.
