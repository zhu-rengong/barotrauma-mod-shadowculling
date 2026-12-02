using Barotrauma.Items.Components;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ConvexHull = Barotrauma.Lights.ConvexHull;
using ConvexHullList = Barotrauma.Lights.ConvexHullList;
using LightManager = Barotrauma.Lights.LightManager;

namespace ShadowCulling;

public partial class Plugin
{
    private const float ShadowPredictionToleranceMultiplier = 1000.0f;

    private const float PredictionNeighborDistance = 10.0f;
    private const float PredictionNeighborDistanceSquared = PredictionNeighborDistance * PredictionNeighborDistance;

    private const float PredictionNeighborSlack = 1.0f;

    private static int PartitionRangeSize => 50;
    private static int ParallelTolerance => (int)(PartitionRangeSize * 1.5);
    public static int ParallelismLevel => Math.Min(Environment.ProcessorCount, 4);

    private const int StageCollect = 0;
    private const int StageFilter = 1;
    private const int StagePredict = 2;
    private const int StageEntitiesHull = 3;
    private const int StageEntitiesMapEntity = 4;
    private const int StageEntitiesCharacter = 5;
    private const int StageCount = 6;

    private static Stopwatch cullingPerformanceTimer = new();
    public static bool IsCullPerformable;
    public static double LastCullingUpdateTime;
    public static int TicksUntilNextCull;
    public static long CullTickAccumulator;
    private static double lastPerformanceLogTime;

    private static readonly long[] stageTicks = new long[StageCount];
    private static readonly long[] stageMaxTicks = new long[StageCount];
    private static readonly long[] lastStageTicks = new long[StageCount];
    private static readonly long[] stageAllocatedBytes = new long[StageCount];
    private static long workerAllocatedBytes;
    private static int windowCullCount;
    private static int windowFrameCount;
    private static long windowTotalTicks;
    private static long windowTotalMaxTicks;
    private static int windowGen0Baseline;
    private static int cullingThreadId;
    private static bool profilingActive;

    private static long statHullsScanned;
    private static long statHullsRejectedByView;
    private static long statDoorsSkipped;
    private static long statShadowsCollected;
    private static long statFilterPairs;
    private static long statFilterRedundantPairs;
    private static long statFilterClips;
    private static long statFilterEarlyBreaks;
    private static long statFilterSurvivors;
    private static long statPredictStart;
    private static long statPredictEnd;
    private static long statPredictChecks;
    private static long statPredictBlocked;
    private static long statPredictApplied;
    private static long statPredictSkipInterval;
    private static long statPredictSkipVelocity;
    private static long statHullCandidates;
    private static long statEntityCandidates;
    private static long statCharacterCandidates;
    private static long statHullCulled;
    private static long statNonHullCulled;
    private static long statEntityPairs;
    private static long statEntityQuadrantRejects;
    private static long statEntityClips;
    private static long statEntityEarlyBreaks;

    public static long PredicateCalls;
    public static long PredicateHits;
    public static long CharacterDrawCalls;
    public static long CharacterDrawHits;

    private static Shadow[] validShadowBuffer = new Shadow[512];
    private static int[] integerRangeBuffer = Enumerable.Range(0, validShadowBuffer.Length).ToArray();
    private static float[] occluderNeighborReachSquared = new float[validShadowBuffer.Length];
    private static Quadrant[] shadowQuadrants = new Quadrant[validShadowBuffer.Length];
    private static PooledLinkedList<int> shadowIndexLinkedList = new();
    private static QuadrantRayRange[] quadrants = [];
    private static List<int> sortedShadowIndices = new(1024);
    private static PooledLinkedList<Segment> shadowClippingOccluders = new();
    private static HashSet<int> predictableOccluderStart = new(1024);
    private static HashSet<int> predictableOccluderEnd = new(1024);

    private static List<Hull> hullsForCulling = new(1024);
    private static List<MapEntity> entitiesForCulling = new(8192);
    private static List<Character> charactersForCulling = new(256);

    private static bool isCullingStateDirty = false;

    private static AttachedProperty<RectangleF> entityVisibleExtents = AttachedProperty<RectangleF>.Create();
    private static AttachedProperty<Hull?> entityHull = AttachedProperty<Hull?>.Create();
    private static AttachedProperty<bool> isEntityCulled = AttachedProperty<bool>.Create(false);
    private static Vector2? previousViewInterpolatedPosition;

    public static Vector2 ViewPosHijacked;

    private static ObjectPool<PooledLinkedList<Segment>> segmentListPool = new(
        static () => new PooledLinkedList<Segment>(),
        onReturn: static list => list.Clear());
    public static Shadow[] ValidShadowBuffer => validShadowBuffer;
    public static List<int> SortedShadowIndices => sortedShadowIndices;
    public static List<Hull> HullsForCulling => hullsForCulling;
    public static AttachedProperty<RectangleF> EntityVisibleExtents => entityVisibleExtents;
    public static AttachedProperty<bool> IsEntityCulled => isEntityCulled;

    public static bool IsDrawingInMainViewport { get; set; } = false;

    /// <summary>Determines whether culling should be allowed based on current game state.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool IsCullingAllowed()
    {
        bool result = CullingEnabled
            && IsDrawingInMainViewport
            && GameMain.LightManager.LosEnabled
            && GameMain.LightManager.LosMode != LosMode.None
            && (GameMain.IsSingleplayer
                ? GameMain.GameSession?.IsRunning ?? false
                : GameMain.Client?.GameStarted ?? false);
        return result;
    }

    /// <summary>One of the four sectors of the view, together with the ray range that covers it.</summary>
    private struct QuadrantRayRange
    {
        /// <summary>The quadrant flag that stands for this sector.</summary>
        public Quadrant Quadrant;

        /// <summary>The rays bounding the sector, re-anchored at the view position on every cull.</summary>
        public RayRange Range;

        public QuadrantRayRange(Quadrant quadrant, in RayRange range)
        {
            Quadrant = quadrant;
            Range = range;
        }
    }

    public partial void InitializeProjectSpecific()
    {
        quadrants =
        [
            new(Quadrant.RightTop, new RayRange(Vector2.Zero, Vector2.UnitX, Vector2.UnitY)),
            new(Quadrant.LeftTop, new RayRange(Vector2.Zero, -Vector2.UnitX, Vector2.UnitY)),
            new(Quadrant.LeftBottom, new RayRange(Vector2.Zero, -Vector2.UnitX, -Vector2.UnitY)),
            new(Quadrant.RightBottom, new RayRange(Vector2.Zero, Vector2.UnitX, -Vector2.UnitY)),
        ];

        ResetCullingStats();
    }

    public partial void DisposeProjectSpecific()
    {
        ClearCullingState();
    }

    public static void TryClearAll()
    {
        if (isCullingStateDirty)
        {
            ClearCullingState();
            DebugConsole.NewMessage("Culling data cleared!");
        }
    }

    private static void ClearCullingState()
    {
        Array.Clear(validShadowBuffer);
        Array.Clear(shadowQuadrants);
        Array.Clear(occluderNeighborReachSquared);
        sortedShadowIndices.Clear();
        shadowIndexLinkedList.Clear();
        shadowClippingOccluders.Clear();
        predictableOccluderStart.Clear();
        predictableOccluderEnd.Clear();
        hullsForCulling.Clear();
        entitiesForCulling.Clear();
        charactersForCulling.Clear();
        entityVisibleExtents.Clear();
        entityHull.Clear();
        isEntityCulled.Clear();
        previousViewInterpolatedPosition = null;
        isCullingStateDirty = false;
        ResetCullingStats();
    }

    public static void CacheStructureVisibleExtents(Structure structure, Vector2 max, Vector2 min)
    {
        RectangleF extents = new RectangleF(MathF.Min(max.X, min.X), MathF.Max(max.Y, min.Y), MathF.Abs(max.X - min.X), MathF.Abs(max.Y - min.Y));
        extents.Offset(-structure.WorldPosition);
        entityVisibleExtents.SetValue(structure, extents);
    }

    public static void PerformEntityCulling()
    {
        cullingPerformanceTimer.Restart();
        bool success = DoCull(out int validShadowNumber);
        cullingPerformanceTimer.Stop();
        CullTickAccumulator += cullingPerformanceTimer.ElapsedTicks / TicksUntilNextCull;

        if (success && DebugLoggingEnabled)
        {
            long elapsedTicks = cullingPerformanceTimer.ElapsedTicks;
            windowCullCount++;
            windowTotalTicks += elapsedTicks;
            if (elapsedTicks > windowTotalMaxTicks) { windowTotalMaxTicks = elapsedTicks; }
            statShadowsCollected += validShadowNumber;
            statFilterSurvivors += sortedShadowIndices.Count;

            if (Timing.TotalTime - lastPerformanceLogTime >= 2.0f)
            {
                LogCullingStats();
                lastPerformanceLogTime = Timing.TotalTime;
            }
        }

        bool DoCull(out int validShadowNumber)
        {
            validShadowNumber = 0;

            if (LightManager.ViewTarget is not Entity viewTarget || Screen.Selected?.Cam is not Camera camera)
            {
                TryClearAll();
                return false;
            }

            bool profiling = DebugLoggingEnabled;
            cullingThreadId = Environment.CurrentManagedThreadId;
            long stageStart = profiling ? Stopwatch.GetTimestamp() : 0;
            long allocStart = profiling ? GC.GetAllocatedBytesForCurrentThread() : 0;

            Vector2 viewTargetPosition = ViewPosHijacked;
            _ = GetViewInterpolatedPosition(viewTarget, viewTargetPosition, out Vector2 viewDirection);

            UpdateQuadrantOrigins(viewTargetPosition);

            CollectVisibleShadows(viewTargetPosition, camera, out validShadowNumber);
            if (profiling)
            {
                RecordStage(StageCollect, stageStart, allocStart);
                stageStart = Stopwatch.GetTimestamp();
                allocStart = GC.GetAllocatedBytesForCurrentThread();
            }

            FilterOutOccludedShadows();
            if (profiling)
            {
                RecordStage(StageFilter, stageStart, allocStart);
                stageStart = Stopwatch.GetTimestamp();
                allocStart = GC.GetAllocatedBytesForCurrentThread();
            }

            ApplyShadowPrediction(viewTargetPosition, viewDirection);
            if (profiling)
            {
                RecordStage(StagePredict, stageStart, allocStart);
            }

            CullEntities(camera);

            isCullingStateDirty = true;

            return true;
        }
    }

    public static bool IsCulledForEntityDraw(Entity entity)
    {
        PredicateCalls++;
        bool culled = IsEntityCulled.GetValue(entity);
        if (culled) { PredicateHits++; }
        return culled;
    }

    public static bool IsCulledForCharacterDraw(Entity entity)
    {
        CharacterDrawCalls++;
        bool culled = IsEntityCulled.GetValue(entity);
        if (culled) { CharacterDrawHits++; }
        return culled;
    }

    public static void RecordFrame()
    {
        bool enabled = DebugLoggingEnabled;
        if (enabled != profilingActive)
        {
            profilingActive = enabled;
            ResetCullingStats();
        }

        if (enabled) { windowFrameCount++; }
    }

    public static void PublishStagePerformanceCounters(int ticksSinceCull)
    {
        if (ticksSinceCull <= 0) { return; }

        GameMain.PerformanceCounter.AddElapsedTicks("Draw:ShadowCulling:Collect", lastStageTicks[StageCollect] / ticksSinceCull);
        GameMain.PerformanceCounter.AddElapsedTicks("Draw:ShadowCulling:Filter", lastStageTicks[StageFilter] / ticksSinceCull);
        GameMain.PerformanceCounter.AddElapsedTicks("Draw:ShadowCulling:Predict", lastStageTicks[StagePredict] / ticksSinceCull);
        GameMain.PerformanceCounter.AddElapsedTicks(
            "Draw:ShadowCulling:Entities",
            (lastStageTicks[StageEntitiesHull] + lastStageTicks[StageEntitiesMapEntity] + lastStageTicks[StageEntitiesCharacter]) / ticksSinceCull);
    }

    private static void RecordStage(int stage, long startTimestamp, long allocatedStart)
    {
        long elapsed = Stopwatch.GetTimestamp() - startTimestamp;
        lastStageTicks[stage] = elapsed;
        stageTicks[stage] += elapsed;
        if (elapsed > stageMaxTicks[stage]) { stageMaxTicks[stage] = elapsed; }
        stageAllocatedBytes[stage] += GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
    }

    private static double StageMeanMs(int stage)
    {
        return stageTicks[stage] * (1000.0 / Stopwatch.Frequency) / Math.Max(1, windowCullCount);
    }

    public static void LogCullingStats()
    {
        int culls = Math.Max(1, windowCullCount);
        int frames = Math.Max(1, windowFrameCount);
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        float averageCullingTime = GameMain.PerformanceCounter?.GetAverageElapsedMillisecs("Draw:ShadowCulling") ?? 0.0f;
        double redundantShare = statFilterPairs > 0 ? statFilterRedundantPairs * 100.0 / statFilterPairs : 0.0;

        double allocatedBytes = 0.0;
        for (int stage = 0; stage < StageCount; stage++) { allocatedBytes += stageAllocatedBytes[stage]; }
        allocatedBytes += workerAllocatedBytes;

        double entityMeanMs = StageMeanMs(StageEntitiesHull) + StageMeanMs(StageEntitiesMapEntity) + StageMeanMs(StageEntitiesCharacter);
        long entityMaxTicks = Math.Max(stageMaxTicks[StageEntitiesHull], Math.Max(stageMaxTicks[StageEntitiesMapEntity], stageMaxTicks[StageEntitiesCharacter]));

        DebugConsole.NewMessage(
            $"Culls {windowCullCount} | Mean {averageCullingTime:F2}ms, total {windowTotalTicks * ticksToMs / culls:F2}/{windowTotalMaxTicks * ticksToMs:F2}ms | " +
            $"Collect {StageMeanMs(StageCollect):F2}/{stageMaxTicks[StageCollect] * ticksToMs:F2}ms | " +
            $"Filter {StageMeanMs(StageFilter):F2}/{stageMaxTicks[StageFilter] * ticksToMs:F2}ms | " +
            $"Predict {StageMeanMs(StagePredict):F2}/{stageMaxTicks[StagePredict] * ticksToMs:F2}ms | " +
            $"Entities {entityMeanMs:F2}/{entityMaxTicks * ticksToMs:F2}ms");

        DebugConsole.NewMessage(
            $"Counts: hulls {statHullsScanned}->{statShadowsCollected / (double)culls:F1} shadows (viewRejected {statHullsRejectedByView}, doorsSkipped {statDoorsSkipped}) | " +
            $"filter pairs {statFilterPairs} (redundant {statFilterRedundantPairs}, {redundantShare:F1}%), clips {statFilterClips}, breaks {statFilterEarlyBreaks}, survivors {statFilterSurvivors / (double)culls:F1} | " +
            $"predict S/E {statPredictStart}/{statPredictEnd}, checks {statPredictChecks}, blocked {statPredictBlocked}, applied {statPredictApplied}, skipInterval {statPredictSkipInterval}, skipVelocity {statPredictSkipVelocity}");

        DebugConsole.NewMessage(
            $"Entities: hulls {statHullCandidates} (culled {statHullCulled}), entities {statEntityCandidates}, characters {statCharacterCandidates}, nonHullCulled {statNonHullCulled} | " +
            $"pairs {statEntityPairs} (quadrantRejected {statEntityQuadrantRejects}), clips {statEntityClips}, breaks {statEntityEarlyBreaks} | " +
            $"GC {allocatedBytes / culls / 1024.0:F2}KB/cull, gen0 {GC.CollectionCount(0) - windowGen0Baseline} | " +
            $"predicate {PredicateCalls / (double)frames:F1}/frame (hits {PredicateHits / (double)frames:F1}), charDraw {CharacterDrawCalls / (double)frames:F1}/frame (hits {CharacterDrawHits / (double)frames:F1}) | " +
            $"ClipPool {segmentListPool.Statistics}");

        ResetCullingStats();
    }

    public static void ResetCullingStats()
    {
        Array.Clear(stageTicks);
        Array.Clear(stageMaxTicks);
        Array.Clear(lastStageTicks);
        Array.Clear(stageAllocatedBytes);
        workerAllocatedBytes = 0;
        windowCullCount = 0;
        windowFrameCount = 0;
        windowTotalTicks = 0;
        windowTotalMaxTicks = 0;
        windowGen0Baseline = GC.CollectionCount(0);
        statHullsScanned = 0;
        statHullsRejectedByView = 0;
        statDoorsSkipped = 0;
        statShadowsCollected = 0;
        statFilterPairs = 0;
        statFilterRedundantPairs = 0;
        statFilterClips = 0;
        statFilterEarlyBreaks = 0;
        statFilterSurvivors = 0;
        statPredictStart = 0;
        statPredictEnd = 0;
        statPredictChecks = 0;
        statPredictBlocked = 0;
        statPredictApplied = 0;
        statPredictSkipInterval = 0;
        statPredictSkipVelocity = 0;
        statHullCandidates = 0;
        statEntityCandidates = 0;
        statCharacterCandidates = 0;
        statHullCulled = 0;
        statNonHullCulled = 0;
        statEntityPairs = 0;
        statEntityQuadrantRejects = 0;
        statEntityClips = 0;
        statEntityEarlyBreaks = 0;
        PredicateCalls = 0;
        PredicateHits = 0;
        CharacterDrawCalls = 0;
        CharacterDrawHits = 0;
    }

    /// <summary>Gets the interpolated position of the view relative to the submarine if applicable.</summary>
    private static Vector2 GetViewInterpolatedPosition(Entity viewTarget, in Vector2 viewTargetCorrectedPosition, out Vector2 viewDirection)
    {
        Vector2 targetPosition = viewTargetCorrectedPosition;
        if (viewTarget.Submarine != null)
        {
            targetPosition -= viewTarget.Submarine.DrawPosition;
        }

        if (!previousViewInterpolatedPosition.HasValue || (targetPosition - previousViewInterpolatedPosition.Value).LengthSquared() > 1e6f)
        {
            previousViewInterpolatedPosition = targetPosition;
        }

        // Apply interpolation for smooth movement
        Vector2 viewInterpolatedPosition = previousViewInterpolatedPosition.Value * 0.9f + targetPosition * 0.1f;

        viewDirection = viewInterpolatedPosition - previousViewInterpolatedPosition.Value;
        previousViewInterpolatedPosition = viewInterpolatedPosition;

        return viewInterpolatedPosition;
    }

    private static void UpdateQuadrantOrigins(Vector2 origin)
    {
        for (int i = 0; i < quadrants.Length; i++)
        {
            ref RayRange range = ref quadrants[i].Range;
            range.UpdateOrigin(origin);
        }
    }

    private static void CollectVisibleShadows(in Vector2 viewTargetPosition, Camera camera, out int validShadowNumber)
    {
        validShadowNumber = 0;
        long hullsScanned = 0;
        long rejectedByView = 0;
        long doorsSkipped = 0;
        Rectangle cameraViewBounds = camera.WorldView;

        foreach (ConvexHullList hullList in ConvexHull.HullLists)
        {
            foreach (ConvexHull convexHull in hullList.List)
            {
                hullsScanned++;
                if (convexHull.IsInvalid || !convexHull.Enabled || convexHull.ShadowVertexCount < 6) { continue; }

                Rectangle convexHullAABB = convexHull.BoundingBox;
                convexHullAABB.Y += convexHullAABB.Height;

                Vector2 offsetToWorld = Vector2.Zero;
                if (convexHull.ParentEntity?.Submarine is Submarine parentSubmarine)
                {
                    offsetToWorld.X = parentSubmarine.DrawPosition.X;
                    offsetToWorld.Y = parentSubmarine.DrawPosition.Y;
                }

                convexHullAABB.X += (int)offsetToWorld.X;
                convexHullAABB.Y += (int)offsetToWorld.Y;

                if (convexHullAABB.X > cameraViewBounds.X + cameraViewBounds.Width
                    || convexHullAABB.X + convexHullAABB.Width < cameraViewBounds.X
                    || convexHullAABB.Y < cameraViewBounds.Y - cameraViewBounds.Height
                    || convexHullAABB.Y - convexHullAABB.Height > cameraViewBounds.Y)
                {
                    rejectedByView++;
                    continue;
                }

                if (convexHull.ParentEntity is Item item
                    && item.GetComponent<Door>() is Door door
                    && (door.OpenState - door.lastOpenState) != 0.0f)
                {
                    doorsSkipped++;
                    continue;
                }

                Vector2 vertex0Position = convexHull.losVertices[0].Pos + convexHull.losOffsets[0] + offsetToWorld;
                Vector2 vertex1Position = convexHull.losVertices[1].Pos + convexHull.losOffsets[1] + offsetToWorld;

                if (Vector2.DistanceSquared(vertex0Position, vertex1Position) < 1.0f) { continue; }

                Vector2 occluderVertexUnitOffset = Vector2.Normalize(vertex1Position - vertex0Position);

                if (validShadowNumber >= validShadowBuffer.Length)
                {
                    int capacity = validShadowBuffer.Length + 128;
                    Array.Resize(ref validShadowBuffer, capacity);
                    Array.Resize(ref occluderNeighborReachSquared, capacity);
                    Array.Resize(ref shadowQuadrants, capacity);
                    EnsureIntRangeCapacity(capacity);
                }

                validShadowBuffer[validShadowNumber] = new(
                    convexHull,
                    lightSource: viewTargetPosition,
                    vertex1: vertex0Position - occluderVertexUnitOffset,
                    vertex2: vertex1Position + occluderVertexUnitOffset
                );

                ref Shadow shadow = ref validShadowBuffer[validShadowNumber];
                ref Segment occluder = ref shadow.Occluder;

                shadow.DistanceToView = (viewTargetPosition - occluder.Center).LengthSquared();

                Quadrant occluderQuadrant = Quadrant.None;
                for (int quadrantIndex = 0; quadrantIndex < quadrants.Length; quadrantIndex++)
                {
                    ref readonly QuadrantRayRange quadrant = ref quadrants[quadrantIndex];
                    if (occluder.IntersectWith(quadrant.Range))
                    {
                        occluderQuadrant |= quadrant.Quadrant;
                    }
                }
                shadow.OccluderQuadrants = occluderQuadrant;
                shadowQuadrants[validShadowNumber] = occluderQuadrant;

                validShadowNumber++;
            }
        }

        statHullsScanned += hullsScanned;
        statHullsRejectedByView += rejectedByView;
        statDoorsSkipped += doorsSkipped;

        CollectionsMarshal.SetCount(sortedShadowIndices, validShadowNumber);
        integerRangeBuffer.AsSpan()
            .Slice(0, validShadowNumber)
            .CopyTo(CollectionsMarshal.AsSpan(sortedShadowIndices));
    }

    private static void EnsureIntRangeCapacity(int capacity)
    {
        int sizeBeforeResize = integerRangeBuffer.Length;
        if (sizeBeforeResize < capacity)
        {
            Array.Resize(ref integerRangeBuffer, capacity);
            for (int i = sizeBeforeResize; i < capacity; i++)
            {
                integerRangeBuffer[i] = i;
            }
        }
    }

    private static void FilterOutOccludedShadows()
    {
        sortedShadowIndices.Sort((s1, s2) => validShadowBuffer[s1].DistanceToView.CompareTo(validShadowBuffer[s2].DistanceToView));

        shadowIndexLinkedList.Clear();
        foreach (int index in CollectionsMarshal.AsSpan(sortedShadowIndices))
        {
            shadowIndexLinkedList.AddLast(index);
        }

        long pairs = 0;
        long redundantPairs = 0;
        long clips = 0;
        long earlyBreaks = 0;
        int survivorsInList = 0;

        Span<Segment> clipBuffer = stackalloc Segment[3];
        PooledLinkedListNode currentShadowNode = shadowIndexLinkedList.Last;

        while (currentShadowNode.IsValid)
        {
            PooledLinkedListNode previousShadowNode = shadowIndexLinkedList.Previous(currentShadowNode);
            int currentShadowIndex = shadowIndexLinkedList[currentShadowNode];
            ref readonly Shadow currentShadow = ref validShadowBuffer[currentShadowIndex];
            ref readonly Segment entireOccluder = ref currentShadow.Occluder;
            Quadrant quadrants = currentShadow.OccluderQuadrants;
            long pairsBeforeCurrent = pairs;

            shadowClippingOccluders.AddLast(entireOccluder);
            shadowIndexLinkedList.Detach(currentShadowNode);

            foreach (int otherShadowIndex in shadowIndexLinkedList)
            {
                pairs++;
                if (!quadrants.HasAnyFlag(shadowQuadrants[otherShadowIndex])) { continue; }

                ref readonly Shadow otherShadow = ref validShadowBuffer[otherShadowIndex];

                PooledLinkedListNode clipNode = shadowClippingOccluders.First;
                if (clipNode.IsNull) { earlyBreaks++; break; }

                do
                {
                    PooledLinkedListNode nextClipNode = shadowClippingOccluders.Next(clipNode);
                    ref readonly Segment occluder = ref shadowClippingOccluders.ValueRef(clipNode);
                    int clipCount = occluder.ClipFrom(otherShadow, clipBuffer);
                    clips++;
                    if (clipCount != 1 || occluder != clipBuffer[0])
                    {
                        for (int clipIndex = 0; clipIndex < clipCount; clipIndex++)
                        {
                            shadowClippingOccluders.AddBefore(clipNode, clipBuffer[clipIndex]);
                        }
                        shadowClippingOccluders.Remove(clipNode);
                    }
                    clipNode = nextClipNode;
                } while (clipNode.IsValid);
            }

            long evaluatedPairs = pairs - pairsBeforeCurrent;
            long nearerUnprocessed = shadowIndexLinkedList.Count - survivorsInList;
            redundantPairs += Math.Max(0L, evaluatedPairs - nearerUnprocessed);

            if (shadowClippingOccluders.Count > 0)
            {
                if (previousShadowNode.IsValid)
                {
                    shadowIndexLinkedList.AttachAfter(previousShadowNode, currentShadowNode);
                }
                else
                {
                    shadowIndexLinkedList.AttachFirst(currentShadowNode);
                }
                survivorsInList++;
            }
            else
            {
                shadowIndexLinkedList.Recycle(currentShadowNode);
            }

            shadowClippingOccluders.Clear();
            currentShadowNode = previousShadowNode;
        }

        sortedShadowIndices.Clear();
        foreach (int shadowIndex in shadowIndexLinkedList)
        {
            sortedShadowIndices.Add(shadowIndex);
        }

        statFilterPairs += pairs;
        statFilterRedundantPairs += redundantPairs;
        statFilterClips += clips;
        statFilterEarlyBreaks += earlyBreaks;
    }

    private static void ApplyShadowPrediction(in Vector2 viewTargetPosition, in Vector2 viewDirection)
    {
        if (CullingInterval <= Timing.Step) { statPredictSkipInterval++; return; }
        if (viewDirection.LengthSquared() <= 0.01f) { statPredictSkipVelocity++; return; }

        Vector2 predictedPosition = viewTargetPosition + viewDirection;

        predictableOccluderStart.Clear();
        predictableOccluderEnd.Clear();
        Span<int> shadowIndices = CollectionsMarshal.AsSpan(sortedShadowIndices);

        long checks = 0;
        long blocked = 0;
        long applied = 0;

        foreach (int currentShadowIndex in shadowIndices)
        {
            ref Segment currentOccluder = ref validShadowBuffer[currentShadowIndex].Occluder;

            Vector2 startToView = viewTargetPosition - currentOccluder.Start;
            if (startToView.CrossProduct(currentOccluder.StartToEnd) * startToView.CrossProduct(viewDirection) < 0.0f)
            {
                predictableOccluderStart.Add(currentShadowIndex);
            }

            Vector2 endToView = viewTargetPosition - currentOccluder.End;
            if (endToView.CrossProduct(currentOccluder.StartToEnd) * endToView.CrossProduct(viewDirection) > 0.0f)
            {
                predictableOccluderEnd.Add(currentShadowIndex);
            }

            float reach = PredictionNeighborDistance + PredictionNeighborSlack + currentOccluder.Length * 0.5f;
            occluderNeighborReachSquared[currentShadowIndex] = reach * reach;
        }

        statPredictStart += predictableOccluderStart.Count;
        statPredictEnd += predictableOccluderEnd.Count;

        foreach (int currentShadowIndex in shadowIndices)
        {
            ref Shadow currentShadow = ref validShadowBuffer[currentShadowIndex];
            ref Segment currentOccluder = ref currentShadow.Occluder;

            if (predictableOccluderStart.Contains(currentShadowIndex))
            {
                foreach (int otherShadowIndex in shadowIndices)
                {
                    checks++;
                    if (currentShadowIndex == otherShadowIndex) { continue; }

                    ref readonly Shadow otherShadow = ref validShadowBuffer[otherShadowIndex];
                    ref readonly Segment otherOccluder = ref otherShadow.Occluder;

                    if (Vector2.DistanceSquared(otherOccluder.Center, currentOccluder.Start) > occluderNeighborReachSquared[otherShadowIndex]
                        || otherOccluder.ToPointDistanceSquared(currentOccluder.Start) >= PredictionNeighborDistanceSquared)
                    {
                        continue;
                    }

                    bool isOtherStartCloseEnough = (otherOccluder.Start - currentOccluder.Start).LengthSquared() < PredictionNeighborDistanceSquared;
                    bool isOtherEndCloseEnough = (otherOccluder.End - currentOccluder.Start).LengthSquared() < PredictionNeighborDistanceSquared;

                    if ((!isOtherStartCloseEnough && !isOtherEndCloseEnough)
                        || (isOtherStartCloseEnough && !predictableOccluderStart.Contains(otherShadowIndex))
                        || (isOtherEndCloseEnough && !predictableOccluderEnd.Contains(otherShadowIndex)))
                    {
                        blocked++;
                        goto SKIP_PREDICATION;
                    }
                }

                float predictionOffset = MathF.Min(
                    MathF.Abs((viewTargetPosition - currentOccluder.Start).VectorAngle(predictedPosition - currentOccluder.Start)) * ShadowPredictionToleranceMultiplier,
                    currentOccluder.Length - 1.0f);

                currentOccluder.Start += Vector2.Normalize(currentOccluder.StartToEnd) * predictionOffset;
                currentShadow.Recalculate(viewTargetPosition, currentOccluder.Start, currentOccluder.End);
                applied++;
            SKIP_PREDICATION:;
            }

            if (predictableOccluderEnd.Contains(currentShadowIndex))
            {
                foreach (int otherShadowIndex in shadowIndices)
                {
                    checks++;
                    if (currentShadowIndex == otherShadowIndex) { continue; }

                    ref readonly Shadow otherShadow = ref validShadowBuffer[otherShadowIndex];
                    ref readonly Segment otherOccluder = ref otherShadow.Occluder;

                    if (Vector2.DistanceSquared(otherOccluder.Center, currentOccluder.End) > occluderNeighborReachSquared[otherShadowIndex]
                        || otherOccluder.ToPointDistanceSquared(currentOccluder.End) >= PredictionNeighborDistanceSquared)
                    {
                        continue;
                    }

                    bool isOtherStartCloseEnough = (otherOccluder.Start - currentOccluder.End).LengthSquared() < PredictionNeighborDistanceSquared;
                    bool isOtherEndCloseEnough = (otherOccluder.End - currentOccluder.End).LengthSquared() < PredictionNeighborDistanceSquared;

                    if ((!isOtherStartCloseEnough && !isOtherEndCloseEnough)
                        || (isOtherStartCloseEnough && !predictableOccluderStart.Contains(otherShadowIndex))
                        || (isOtherEndCloseEnough && !predictableOccluderEnd.Contains(otherShadowIndex)))
                    {
                        blocked++;
                        goto SKIP_PREDICATION;
                    }
                }

                float predictionOffset = MathF.Min(
                    MathF.Abs((viewTargetPosition - currentOccluder.End).VectorAngle(predictedPosition - currentOccluder.End)) * ShadowPredictionToleranceMultiplier,
                    currentOccluder.Length - 1.0f);

                currentOccluder.End += Vector2.Normalize(-currentOccluder.StartToEnd) * predictionOffset;
                currentShadow.Recalculate(viewTargetPosition, currentOccluder.Start, currentOccluder.End);
                applied++;
            SKIP_PREDICATION:;
            }
        }

        statPredictChecks += checks;
        statPredictBlocked += blocked;
        statPredictApplied += applied;
    }

    private static void CullEntities(Camera camera)
    {
        bool profiling = DebugLoggingEnabled;
        long stageStart = profiling ? Stopwatch.GetTimestamp() : 0;
        long allocStart = profiling ? GC.GetAllocatedBytesForCurrentThread() : 0;

        totalHullCulled = 0;
        totalNonHullCulled = 0;

        isEntityCulled.InvalidateAll();

        hullsForCulling.Clear();
        foreach (Hull hull in Hull.HullList)
        {
            if (hull.Submarine is Submarine sub && Submarine.visibleSubs.Contains(sub)
                && hull.Volume > 40000.0f && hull.RectWidth > 200.0f && hull.RectHeight > 200.0f
                && Submarine.RectsOverlap(hull.WorldRect, camera.WorldView))
            {
                hullsForCulling.Add(hull);
            }
        }

        statHullCandidates += hullsForCulling.Count;

        if (hullsForCulling.Count > ParallelTolerance)
        {
            Partitioner.Create(0, hullsForCulling.Count, PartitionRangeSize)
                .AsParallel()
                .WithDegreeOfParallelism(ParallelismLevel)
                .ForAll(CullHulls);
        }
        else
        {
            Cull(hullsForCulling, 0, hullsForCulling.Count, ref totalHullCulled);
        }

        statHullCulled += totalHullCulled;

        if (profiling)
        {
            RecordStage(StageEntitiesHull, stageStart, allocStart);
            stageStart = Stopwatch.GetTimestamp();
            allocStart = GC.GetAllocatedBytesForCurrentThread();
        }

        entitiesForCulling.Clear();
        if (Submarine.visibleEntities is { } visibleEntities)
        {
            entitiesForCulling.AddRange(visibleEntities);
        }

        statEntityCandidates += entitiesForCulling.Count;

        if (entitiesForCulling.Count > ParallelTolerance)
        {
            Partitioner.Create(0, entitiesForCulling.Count, PartitionRangeSize)
                .AsParallel()
                .WithDegreeOfParallelism(ParallelismLevel)
                .ForAll(CullOtherEntities);
        }
        else
        {
            Cull(entitiesForCulling, 0, entitiesForCulling.Count, ref totalNonHullCulled);
        }

        if (profiling)
        {
            RecordStage(StageEntitiesMapEntity, stageStart, allocStart);
            stageStart = Stopwatch.GetTimestamp();
            allocStart = GC.GetAllocatedBytesForCurrentThread();
        }

        charactersForCulling.Clear();
        foreach (Character character in Character.CharacterList)
        {
            if (character.IsVisible)
            {
                charactersForCulling.Add(character);
            }
        }

        statCharacterCandidates += charactersForCulling.Count;

        Cull(charactersForCulling, 0, charactersForCulling.Count, ref totalNonHullCulled);

        statNonHullCulled += totalNonHullCulled;

        if (profiling)
        {
            RecordStage(StageEntitiesCharacter, stageStart, allocStart);
        }
    }

    private static int totalHullCulled;
    private static int totalNonHullCulled;

    private static Action<Tuple<int, int>> CullHulls = static range => Cull(hullsForCulling, range.Item1, range.Item2, ref totalHullCulled);
    private static Action<Tuple<int, int>> CullOtherEntities = static range => Cull(entitiesForCulling, range.Item1, range.Item2, ref totalNonHullCulled);

    private static void Cull<T>(List<T> entities, int fromInclusive, int toExclusive, ref int totalCulled) where T : Entity
    {
        Span<Segment> entityEdges = stackalloc Segment[8];
        Span<Segment> edgeClipBuffer = stackalloc Segment[3];
        Span<int> shadowIndices = CollectionsMarshal.AsSpan(sortedShadowIndices);
        using var clippingEdgesLease = segmentListPool.RentLease(out PooledLinkedList<Segment> clippingEdges);
        Vector2 viewPosition = ViewPosHijacked;
        int entitiesCulled = 0;
        long pairs = 0;
        long quadrantRejects = 0;
        long clips = 0;
        long earlyBreaks = 0;
        long allocatedStart = GC.GetAllocatedBytesForCurrentThread();

        for (int index = fromInclusive; index < toExclusive; index++)
        {
            T entity = entities[index];

            RectangleF entityAABB;

            if (typeof(T) == typeof(Hull) && entity is Hull hull)
            {
                if (hull.BallastFlora is not null) { continue; }
                entityAABB = hull.WorldRect;
            }
            else if (typeof(T) == typeof(Character) && entity is Character { IsLocalPlayer: false } character)
            {
                entityAABB = EntityBounds.CalculateDynamic(character);
            }
            else if (typeof(T) == typeof(MapEntity))
            {
                if (entity is Item item)
                {
                    if (!item.cachedVisibleExtents.HasValue || item.IsHidden || !item.Visible || item.isWire)
                    {
                        continue;
                    }

                    entityAABB = item.cachedVisibleExtents.Value;
                    entityAABB.Width -= entityAABB.X;
                    entityAABB.Height -= entityAABB.Y;
                    entityAABB.Y += entityAABB.Height;
                    entityAABB.Offset(item.DrawPosition);

                    if (item.CurrentHull is Hull itemHull && isEntityCulled.GetValue(itemHull))
                    {
                        RectangleF hullAABB = itemHull.WorldRect;
                        if (entityAABB.X > hullAABB.X
                            && entityAABB.Y < hullAABB.Y
                            && entityAABB.X + entityAABB.Width < hullAABB.X + hullAABB.Width
                            && entityAABB.Y - entityAABB.Height > hullAABB.Y - hullAABB.Height)
                        {
                            goto CULL;
                        }
                    }
                }
                else if (entity is Structure structure)
                {
                    if (structure.IsHidden)
                    {
                        continue;
                    }

                    entityAABB = entityVisibleExtents.GetValue(structure);
                    entityAABB.Offset(structure.DrawPosition);

                    Hull? structureHull = entityHull.GetOrAdd(structure, static s => Hull.FindHull(s.WorldPosition));

                    if (structureHull != null && isEntityCulled.GetValue(structureHull))
                    {
                        RectangleF hullAABB = structureHull.WorldRect;
                        if (entityAABB.X > hullAABB.X
                          && entityAABB.Y < hullAABB.Y
                          && entityAABB.X + entityAABB.Width < hullAABB.X + hullAABB.Width
                          && entityAABB.Y - entityAABB.Height > hullAABB.Y - hullAABB.Height)
                        {
                            goto CULL;
                        }
                    }
                }
                else
                {
                    continue;
                }
            }
            else
            {
                continue;
            }

            float xMin = entityAABB.X;
            float xMax = entityAABB.X + entityAABB.Width;
            if (xMin > xMax) { (xMin, xMax) = (xMax, xMin); }

            float yMin = entityAABB.Y - entityAABB.Height;
            float yMax = entityAABB.Y;
            if (yMin > yMax) { (yMin, yMax) = (yMax, yMin); }

            Vector2 leftTop = new(xMin, yMax);
            Vector2 rightTop = new(xMax, yMax);
            Vector2 leftBottom = new(xMin, yMin);
            Vector2 rightBottom = new(xMax, yMin);

            entityEdges[4] = new Segment(leftTop, rightTop);
            entityEdges[5] = new Segment(rightTop, rightBottom);
            entityEdges[6] = new Segment(rightBottom, leftBottom);
            entityEdges[7] = new Segment(leftBottom, leftTop);

            bool left = xMin - viewPosition.X <= 0.0f;
            bool right = xMax - viewPosition.X >= 0.0f;
            bool bottom = yMin - viewPosition.Y <= 0.0f;
            bool top = yMax - viewPosition.Y >= 0.0f;

            if (left && right && bottom && top) { goto SKIP; }

            Quadrant entityQuadrant = Quadrant.None;
            if (right)
            {
                if (top) { entityQuadrant |= Quadrant.RightTop; }
                if (bottom) { entityQuadrant |= Quadrant.RightBottom; }
            }
            if (left)
            {
                if (top) { entityQuadrant |= Quadrant.LeftTop; }
                if (bottom) { entityQuadrant |= Quadrant.LeftBottom; }
            }

            int edgeCount = 0;

            switch (entityQuadrant)
            {
                case Quadrant.RightTop:
                    entityEdges[edgeCount++] = entityEdges[7];
                    entityEdges[edgeCount++] = entityEdges[6];
                    break;
                case Quadrant.LeftTop:
                    entityEdges[edgeCount++] = entityEdges[5];
                    entityEdges[edgeCount++] = entityEdges[6];
                    break;
                case Quadrant.LeftBottom:
                    entityEdges[edgeCount++] = entityEdges[4];
                    entityEdges[edgeCount++] = entityEdges[5];
                    break;
                case Quadrant.RightBottom:
                    entityEdges[edgeCount++] = entityEdges[7];
                    entityEdges[edgeCount++] = entityEdges[4];
                    break;
                case Quadrant.Top:
                    entityEdges[edgeCount++] = entityEdges[6];
                    break;
                case Quadrant.Left:
                    entityEdges[edgeCount++] = entityEdges[5];
                    break;
                case Quadrant.Bottom:
                    entityEdges[edgeCount++] = entityEdges[4];
                    break;
                case Quadrant.Right:
                    entityEdges[edgeCount++] = entityEdges[7];
                    break;
                default:
                    goto SKIP;
            }

            for (int edgeIndex = 0; edgeIndex < edgeCount; edgeIndex++)
            {
                clippingEdges.AddLast(entityEdges[edgeIndex]);

                foreach (int shadowIndex in shadowIndices)
                {
                    pairs++;
                    if (!entityQuadrant.HasAnyFlag(shadowQuadrants[shadowIndex])) { quadrantRejects++; continue; }

                    ref readonly Shadow shadow = ref validShadowBuffer[shadowIndex];
                    PooledLinkedListNode clipNode = clippingEdges.First;
                    if (clipNode.IsNull) { break; }

                    do
                    {
                        PooledLinkedListNode nextClipNode = clippingEdges.Next(clipNode);
                        ref readonly Segment edge = ref clippingEdges.ValueRef(clipNode);
                        int clipCount = edge.ClipFrom(shadow, edgeClipBuffer);
                        clips++;
                        if (clipCount != 1 || edge != edgeClipBuffer[0])
                        {
                            for (int clipIndex = 0; clipIndex < clipCount; clipIndex++)
                            {
                                clippingEdges.AddBefore(clipNode, edgeClipBuffer[clipIndex]);
                            }
                            clippingEdges.Remove(clipNode);
                        }
                        clipNode = nextClipNode;
                    } while (clipNode.IsValid);

                    if (clippingEdges.Count == 0) { earlyBreaks++; break; }
                }

                bool refuseCulling = clippingEdges.Count > 0;

                clippingEdges.Clear();

                if (refuseCulling)
                {
                    goto SKIP;
                }
            }
        CULL:;
            isEntityCulled.SetValue(entity, true);
            entitiesCulled++;

        SKIP:;
        }

        Interlocked.Add(ref statEntityPairs, pairs);
        Interlocked.Add(ref statEntityQuadrantRejects, quadrantRejects);
        Interlocked.Add(ref statEntityClips, clips);
        Interlocked.Add(ref statEntityEarlyBreaks, earlyBreaks);
        Interlocked.Add(ref totalCulled, entitiesCulled);

        if (Environment.CurrentManagedThreadId != cullingThreadId)
        {
            Interlocked.Add(ref workerAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - allocatedStart);
        }
    }
}
