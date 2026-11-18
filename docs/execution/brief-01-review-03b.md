# Review03b: textured rasterization and coordinate transforms

Fresh independent Deep/adversarial context. Read AGENTS.md/externalBrief01 and
EXECUTION, ADR0024–27, execution/source/texture contracts, actual source+fixtures.
Candidate4b08a7b+workingdiff; frozen scope below. Decoder/mips reviewed separately
03a: mip/TXM2 no concrete defect; decoder F1/F2 high remain unresolved and are
being handled in disjoint decoder files. Do not approve those by implication.

Frozen: Texture/FaceTextureSampler.cs, Renderers/SurfaceRasterizer.cs and
OBBRenderer/OBBRenderer.cs, UnitTests/Rendering/TextureSamplingTests.cs. Also root
ParametricMesher UV boundary fix (topimageV=.5-profileY, sideV=1-pathpercent),
GeometryMesh comment and ShapeMeshTests capY golden, TextureDetailTests pipeline
fixtures. Root owns those latter files, all currently stable. Read mip types as
interfaces; do not review decoder as part of this scope.

45focused sampler/detail/geometry tests passed0warnings/errors in3s
(step3-results/step3-sampling-fixed.trx). Broader Rendering category is running
--no-build; inspect retained results when finished. Images step3/ show repeated,
signed-repeatU/V,offset,rotation±,planar,fenceholes,hiddenpicturegray,mixedalpha.

Shared invariant: GeometryMesh.UV is image-row down. Pinned viewercreateCap
llvolume.cpp5957–5971 nativeT=profileY+.5 implies imageV=.5-profileY; priorgeometry
had an extra flip, now removed. Native sideTexT pathpercent flips once. Sampler
conjugates native viewerTEtransform into imageUV: U=ru*(cos*dU-sin*dV)+offU+.5,
V=rv*(sin*dU+cos*dV)-offV+.5. Planar mapping uses verified local normal+scale.
Effective repeats/offsets/rotation/tint/alpha, unknownmapping omission, finite
metadata and knowninvisible/unknowntexture behavior remain enforced beforefetch.

Pertriangle transformedUV gradients choose finest permitted mip by largest
Jacobian singularvalue <=1texel/outputpixel, with1x1 area mean at heavyrepeats.
Rasterizer keeps constantcolor overload for invariantfixtures, but production
uses sampledmips, never oldaveragefallback. Each covered sample shares depth/UV
barycentrics, bothpasses classify its actualsampledalpha, transparenttexels add
nothing, opaqueocclusion and sortedpartialalpha/waterfog remain. No per-pixel
allocation/assetread. Layer/work limits and normalized originalroot/local/final
rotations unchanged. Processor2 privatecache persistsmips; png-v1 unchanged.

Adversarial priorities: transformation sign/order+roworigin against primaryviewer,
planar+negative repeats, mip density/image-scaling alias, mixedalpha depth across
sameface/sharededges, finite extreme metadata/overflow, opacity thresholds and
texture misses, invariantregressions/cancellation. Check tests independently, not
just implementation-derived expectations. Any remainingdecoderhighfindings stay
stage3 blockers until resolved by03a followup. No implementationedits/builds/tests/
commits/spawns. Own NEW brief-01-review-03b-findings.md only. Reportseverity,
path:line,requirement,evidence,suggestedcheck and releasefreeze promptly.
