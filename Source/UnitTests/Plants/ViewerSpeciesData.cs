using System.Collections.Generic;

namespace UnitTests.Plants;

/// <summary>
/// Species definitions transcribed from the pinned viewer's app_settings/trees.xml and grass.xml
/// (phoenix-firestorm e5a7184ae263644d4d65d0c6d0a9ab227f9696b8). Generated once from those two files by a throwaway
/// script and committed as literals; it is not produced from LindenPlantTable.g.cs, so it is an independent oracle
/// for it. Parameters follow the XML attribute order. depth and trunk_depth are integers because the viewer
/// truncates them (an XML value of "3.0" loads as 3); the others are the XML text as a float literal.
/// </summary>
internal static class ViewerSpeciesData {
    internal sealed record TreeSettings(int Id, string Name, string Texture, float Droop, float Twist, float Branches, int Depth, float ScaleStep, int TrunkDepth, float BranchLength, float TrunkLength, float LeafScale, float BillboardScale, float BillboardRatio, float TrunkAspect, float BranchAspect, float LeafRotate, float NoiseMag, float NoiseScale, float Taper, float RepeatZ);

    internal sealed record GrassSettings(int Id, string Name, string Texture, float BladeSizeX, float BladeSizeY);

    internal const int GrassMaxBlades = 32;
    internal const float GrassBladeBase = 0.25f, GrassBladeHeight = 0.5f, GrassDistributionSd = 0.15f; // llvograss.cpp 51-54

    internal static readonly IReadOnlyList<TreeSettings> Trees = [
        new(0, "Pine 1", "0187babf-6c0d-5891-ebed-4ecab1426683", 60.0f, 5.0f, 5.0f, 1, 0.7f, 6, 8.0f, 11.5f, 22.0f, 39.5f, 1.1f, 0.1f, 0.05f, 20.0f, 0.5f, 2.5f, 0.8f, 3f),
        new(1, "Oak", "8a515889-eac9-fb55-8eba-d2dc09eb32c8", 35.0f, 3.0f, 4.0f, 3, 0.7f, 0, 3.0f, 3.8f, 7.0f, 10.25f, 1.0f, 0.15f, 0.07f, 0.0f, 1.2f, 4.0f, 0.3f, 4f),
        new(2, "Tropical Bush 1", "5bc11cd6-2f40-071e-a8da-0903394204f9", 10.0f, 0.0f, 6.0f, 1, 0.5f, 1, 0.5f, 0.15f, 7.5f, 5.0f, 1.25f, 1.0f, 0.08f, 0.0f, 1.0f, 1.0f, 0.2f, 1f),
        new(3, "Palm 1", "ca4e8c27-473c-eb1c-2f5d-50ee3f07d85c", 0.0f, 0.0f, 3.0f, 1, 0.5f, 0, 0.7f, 9.0f, 10.0f, 13.25f, 1.0f, 0.035f, 0.03f, 0.0f, 0.2f, 6.0f, 0.7f, 10f),
        new(4, "Dogwood", "64367bd1-697e-b3e6-0b65-3f862a577366", 30.0f, 0.0f, 3.0f, 2, 0.7f, 1, 2.75f, 4.0f, 5.5f, 10.0f, 1.0f, 0.06f, 0.05f, 0.0f, 1.5f, 2.0f, 0.8f, 3f),
        new(5, "Tropical Bush 2", "cdd9a9fc-6d0b-f90d-8416-c72b6019bca8", 10.0f, 0.0f, 3.0f, 1, 0.5f, 1, 0.5f, 0.15f, 6.0f, 4.5f, 0.9f, 1.0f, 0.08f, 0.0f, 1.0f, 1.0f, 0.2f, 1f),
        new(6, "Palm 2", "2d784476-d0db-9979-0cff-9408745a7cf3", 0.0f, 0.0f, 3.0f, 1, 0.5f, 0, 0.7f, 10.0f, 7.5f, 13.5f, 1.0f, 0.035f, 0.03f, 0.0f, 0.2f, 6.0f, 0.6f, 12f),
        new(7, "Cypress 1", "fb2ae204-3fd1-df33-594f-c9f882830e66", 30.0f, 0.0f, 3.0f, 4, 0.5f, 0, 10.0f, 10.0f, 70.0f, 22.5f, 1.0f, 0.05f, 0.03f, 0.0f, 1.2f, 1.0f, 0.5f, 6f),
        new(8, "Cypress 2", "30047cec-269d-408e-0c30-b2603b887268", 30.0f, 0.0f, 3.0f, 4, 0.6f, 3, 7.5f, 10.0f, 35.0f, 25.0f, 0.8f, 0.05f, 0.04f, 0.0f, 1.2f, 1.0f, 0.5f, 5f),  // XML trunk_depth="3.0", truncated by the viewer
        new(9, "Pine 2", "d691a01c-13b7-578d-57c0-5caef0b4e7e1", 50.0f, 7.5f, 4.0f, 2, 0.7f, 6, 6.0f, 10.0f, 15.5f, 33.0f, 1.35f, 0.1f, 0.08f, 5.0f, 0.5f, 2.5f, 0.7f, 3f),  // XML trunk_depth="6.0", truncated by the viewer
        new(10, "Plumeria", "6de37e4e-7029-61f5-54b8-f5e63f983f58", 8.0f, 7.0f, 3.0f, 2, 0.6f, 0, 3.0f, 0.1f, 20f, 10.0f, 1.35f, 0.10f, 0.075f, 0.0f, 0f, 0f, 0.85f, 2f),
        new(11, "Winter Pine 1", "10d2a01a-0818-84b9-4b96-c2eb63256519", 90.0f, 2.5f, 6.0f, 1, 0.66f, 8, 0.0f, 4f, 6.75f, 12.5f, 0.6f, 0.1f, 0.05f, 0.0f, 0.0f, 2.5f, 0.85f, 2f),
        new(12, "Winter Aspen", "7c0cf89b-44b1-1ce2-dd74-07102a98ac2a", 85.0f, 3.0f, 5f, 1, 0.6f, 8, 3.0f, 4.5f, 8f, 12f, 0.675f, 0.06f, 0.05f, 0.0f, 0.75f, 2.5f, 0.8f, 2f),
        new(13, "Winter Pine 2", "67931331-0c02-4876-1255-28770896c6a2", 140.0f, 5.0f, 6.0f, 1, 0.6f, 7, 0.0f, 3f, 5.0f, 7.5f, 0.5f, 0.1f, 0.05f, 0.0f, 0.750f, 2.5f, 0.5f, 2f),
        new(14, "Eucalyptus", "a6162133-724b-54df-a12f-51cd070ad6f3", 20.0f, 5.0f, 3.6f, 4, 0.6f, 0, 12.0f, 8.0f, 33.0f, 24f, 1.3f, 0.15f, 0.08f, 0.0f, 0f, 0f, 0.675f, 3f),
        new(15, "Fern", "8872f2b8-31db-42d8-580a-b3e4a91262de", 12.0f, 0.0f, 7.0f, 1, 0.5f, 0, 0.01f, 0.0f, 4f, 3.5f, 0.85f, 1.0f, 0.08f, 0.0f, 1.0f, 1.0f, 0.2f, 1f),  // XML trunk_depth="0.1", truncated by the viewer
        new(16, "Eelgrass", "96b4de31-f4fa-337d-ec78-451e3609769e", 0.0f, 0.0f, 5.0f, 1, 0.5f, 1, 0.5f, 0.15f, 5.0f, 3.0f, 1.0f, 1.0f, 0.08f, 0.0f, 1.0f, 1.0f, 0.2f, 1f),
        new(17, "Sea Sword", "5894e2e7-ab8d-edfa-e61c-18cf16854ba3", 0.0f, 0.0f, 6.0f, 1, 0.7f, 1, 0.0f, 0.0f, 2.0f, 2.0f, 1.0f, 1.0f, 1.0f, 0.0f, 0.5f, 0.0f, 0.0f, 1f),
        new(18, "Kelp 1", "2caf1179-7861-6ff3-4b7d-46e17780bdfa", -15.0f, 0.0f, 1.0f, 1, 1.0f, 3, 2.5f, 0.75f, 1.85f, 4.9f, 1.0f, 0.04f, 0.05f, 0.0f, 1.0f, 2.0f, 0.8f, 2f),
        new(19, "Beach Grass 1", "18fb888b-e8f1-dce7-7da7-321d651ea6b0", 0.0f, 0.0f, 4.0f, 1, 0.7f, 1, 0.0f, 0.0f, 4.0f, 2.5f, 1.2f, 1.0f, 1.0f, 0.0f, 0.5f, 0.0f, 0.0f, 1f),
        new(20, "Kelp 2", "2a4880b6-b7a3-690a-2049-bfbe38eafb9f", -15.0f, 0.0f, 1.0f, 1, 1.0f, 3, 2.5f, 1.35f, 2.0f, 4.9f, 1.0f, 0.025f, 0.05f, 0.0f, 1.0f, 2.0f, 0.8f, 2f),
    ];

    internal static readonly IReadOnlyList<GrassSettings> Grasses = [
        new(0, "Grass 0", "6c4727b8-ac79-ba44-3b81-f9aa887b47eb", 1.35f, 1.35f),
        new(1, "Grass 1", "79504bf5-c3ec-0763-6563-d843de66d0a1", 1.0f, 0.66f),
        new(2, "Grass 2", "6c4727b8-ac79-ba44-3b81-f9aa887b47eb", 1.8f, 1.8f),
        new(3, "Grass 3", "99bd60a2-3250-efc9-2e39-2fbcadefbecc", 1.0f, 1.0f),
        new(4, "Grass 4", "7a2b3a4a-53c2-53ac-5716-aac7d743c020", 2.25f, 2.25f),
        new(5, "undergrowth_1", "8f458549-173b-23ff-d4ff-bfaa5ea2371b", 2.0f, 2.0f),
    ];
}
