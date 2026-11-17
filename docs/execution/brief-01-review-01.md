# Review packet 01: visibility and processed region store

Candidate: branch brief/01-shape-approximation, starting HEAD eb998b1f78f838f9a890e776cdffdf10d6536787 plus current working changes in listed paths. Shape worker owns separate future paths; exclude those from this review. No worker conversation history is required or supplied.

Read AGENTS.md, external Brief01 and EXECUTION; ADRs 0003,0017,0018,0019,0024,0025; docs/execution/brief-01-source-evidence.md. Inspect current implementation and fixtures, not just reports. Baseline build (0 warnings/errors) and 81 container-free tests passed before changes; native report artifacts/brief-01/before. Step1 native test log artifacts/brief-01/step1-test.log and images step1; coordinator will report completion. These tests include store+region reuse tests because Category Rendering.

Review scope:
- Texture/Texture.cs, TextureCache.cs, TextureCache.Region.cs, TextureSummaryCodec.cs
- Renderers/OBBRenderer/OBBRenderer.cs, Renderers/SurfaceRasterizer.cs
- ProcessedData/**, ConfigurationValidation.cs, Program.cs, MapUpdateCoordinator.cs
- Source/Configuration/AppConfiguration.cs, samples, ADR0024/25 and docs configuration
- UnitTests/Rendering/{VisibilityTests,ProcessedStoreTests,RegionReuseTests}.cs, changes in TextureTests/PixelTests; Configuration/ProcessedPathTests.cs

Contracts: one renderer currently still boxes until step2; combined alpha, area mean over every source pixel, opaque share, uncertain prim texture visibility omitted; terrain fallback stays. Exact invisiprim/transparent UUIDs verified upstream. Terrain depth per pixel and default viewer water fog. Two-pass opaque depth then sorted alpha fragments; whole pixel object contribution omitted on >16 translucent layers; full-tile work limits abort. Geometry must not escape terrain/depth/alpha via malformed data. No selectable old behavior.

Store: optional private path, no overlap with public or raw storage including linked ancestors; directory lifetime FileShare.None lock, held through draining; failure degrades. Flat sorted checksummed/versioned/bounded whole table. Each render uses AsyncLocal scope; only successful awaited values register, explicit commit after tile image+lookup, scope disposal never commits. Late/cancelled only waiter gives no raw or derived persistence authority; shared surviving caller may authorize raw persistence. Disk hit seeds global bounded LRU; background shared operation context suppressed. Authoritative DAL lease alone authorizes region removal; offline kept. Cancellation never releases resource/write ownership before draining.

Adversarial priorities: paint invisible content via alpha, malformed TE, corrupt/missing texture, water/terrain, triangle depth/tie/layer behavior; private path aliases; corrupt/oversized/checksummed cache parser; restart identity and failed-render retention; raw and processed persistence after sole-waiter cancel; lease release ordering. Missing runtime cases are findings with suggested checks, not assumed passing. Service integration remains pending final assembly.

Report severity, path:line, violated requirement, evidence and suggested check. No implementation edits, commits, new agents, or concurrent builds/tests. Review scope is frozen until your report; return review findings in a NEW docs/execution/brief-01-review-01-findings.md (you own only it) and message coordinator. Independent fresh Deep high.
