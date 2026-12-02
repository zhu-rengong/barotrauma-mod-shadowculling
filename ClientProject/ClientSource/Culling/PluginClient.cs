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

    private static Stopwatch cullingPerformanceTimer = new();
    public static bool IsCullPerformable;
    public static double LastCullingUpdateTime;
    public static int TicksUntilNextCull;
    public static long CullTickAccumulator;
    private static double lastPerformanceLogTime;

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

        if (success && DebugLoggingEnabled && Timing.TotalTime - lastPerformanceLogTime >= 2.0f)
        {
            float averageCullingTime = GameMain.PerformanceCounter.GetAverageElapsedMillisecs("Draw:ShadowCulling");
            DebugConsole.NewMessage(
                $"Mean: {averageCullingTime:F2}ms | " +
                $"Cull(Hull): {totalHullCulled}/{hullsForCulling.Count} | " +
                $"Cull(NonHull): {totalNonHullCulled}/{entitiesForCulling.Count + charactersForCulling.Count} | " +
                $"Shadows: {sortedShadowIndices.Count}/{validShadowNumber} | " +
                $"ClipPool: {segmentListPool.Statistics}");
            lastPerformanceLogTime = Timing.TotalTime;
        }

        bool DoCull(out int validShadowNumber)
        {
            validShadowNumber = 0;

            if (LightManager.ViewTarget is not Entity viewTarget || Screen.Selected?.Cam is not Camera camera)
            {
                TryClearAll();
                return false;
            }

            Vector2 viewTargetPosition = ViewPosHijacked;
            _ = GetViewInterpolatedPosition(viewTarget, viewTargetPosition, out Vector2 viewDirection);

            UpdateQuadrantOrigins(viewTargetPosition);

            CollectVisibleShadows(viewTargetPosition, camera, out validShadowNumber);
            FilterOutOccludedShadows();
            ApplyShadowPrediction(viewTargetPosition, viewDirection);

            CullEntities(camera);

            isCullingStateDirty = true;

            return true;
        }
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
        Rectangle cameraViewBounds = camera.WorldView;

        foreach (ConvexHullList hullList in ConvexHull.HullLists)
        {
            foreach (ConvexHull convexHull in hullList.List)
            {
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
                    continue;
                }

                if (convexHull.ParentEntity is Item item
                    && item.GetComponent<Door>() is Door door
                    && (door.OpenState - door.lastOpenState) != 0.0f)
                {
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

        Span<Segment> clipBuffer = stackalloc Segment[3];
        PooledLinkedListNode currentShadowNode = shadowIndexLinkedList.Last;

        while (currentShadowNode.IsValid)
        {
            PooledLinkedListNode previousShadowNode = shadowIndexLinkedList.Previous(currentShadowNode);
            int currentShadowIndex = shadowIndexLinkedList[currentShadowNode];
            ref readonly Shadow currentShadow = ref validShadowBuffer[currentShadowIndex];
            ref readonly Segment entireOccluder = ref currentShadow.Occluder;
            Quadrant quadrants = currentShadow.OccluderQuadrants;

            shadowClippingOccluders.AddLast(entireOccluder);
            shadowIndexLinkedList.Detach(currentShadowNode);

            foreach (int otherShadowIndex in shadowIndexLinkedList)
            {
                if (!quadrants.HasAnyFlag(shadowQuadrants[otherShadowIndex])) { continue; }

                ref readonly Shadow otherShadow = ref validShadowBuffer[otherShadowIndex];

                PooledLinkedListNode clipNode = shadowClippingOccluders.First;
                if (clipNode.IsNull) { break; }

                do
                {
                    PooledLinkedListNode nextClipNode = shadowClippingOccluders.Next(clipNode);
                    ref readonly Segment occluder = ref shadowClippingOccluders.ValueRef(clipNode);
                    int clipCount = occluder.ClipFrom(otherShadow, clipBuffer);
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
    }

    private static void ApplyShadowPrediction(in Vector2 viewTargetPosition, in Vector2 viewDirection)
    {
        if (CullingInterval <= Timing.Step) { return; }
        if (viewDirection.LengthSquared() <= 0.01f) { return; }

        Vector2 predictedPosition = viewTargetPosition + viewDirection;

        predictableOccluderStart.Clear();
        predictableOccluderEnd.Clear();
        Span<int> shadowIndices = CollectionsMarshal.AsSpan(sortedShadowIndices);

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

        foreach (int currentShadowIndex in shadowIndices)
        {
            ref Shadow currentShadow = ref validShadowBuffer[currentShadowIndex];
            ref Segment currentOccluder = ref currentShadow.Occluder;

            if (predictableOccluderStart.Contains(currentShadowIndex))
            {
                foreach (int otherShadowIndex in shadowIndices)
                {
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
                        goto SKIP_PREDICATION;
                    }
                }

                float predictionOffset = MathF.Min(
                    MathF.Abs((viewTargetPosition - currentOccluder.Start).VectorAngle(predictedPosition - currentOccluder.Start)) * ShadowPredictionToleranceMultiplier,
                    currentOccluder.Length - 1.0f);

                currentOccluder.Start += Vector2.Normalize(currentOccluder.StartToEnd) * predictionOffset;
                currentShadow.Recalculate(viewTargetPosition, currentOccluder.Start, currentOccluder.End);
            SKIP_PREDICATION:;
            }

            if (predictableOccluderEnd.Contains(currentShadowIndex))
            {
                foreach (int otherShadowIndex in shadowIndices)
                {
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
                        goto SKIP_PREDICATION;
                    }
                }

                float predictionOffset = MathF.Min(
                    MathF.Abs((viewTargetPosition - currentOccluder.End).VectorAngle(predictedPosition - currentOccluder.End)) * ShadowPredictionToleranceMultiplier,
                    currentOccluder.Length - 1.0f);

                currentOccluder.End += Vector2.Normalize(-currentOccluder.StartToEnd) * predictionOffset;
                currentShadow.Recalculate(viewTargetPosition, currentOccluder.Start, currentOccluder.End);
            SKIP_PREDICATION:;
            }
        }
    }

    private static void CullEntities(Camera camera)
    {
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

        entitiesForCulling.Clear();
        if (Submarine.visibleEntities is { } visibleEntities)
        {
            entitiesForCulling.AddRange(visibleEntities);
        }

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

        charactersForCulling.Clear();
        foreach (Character character in Character.CharacterList)
        {
            if (character.IsVisible)
            {
                charactersForCulling.Add(character);
            }
        }

        Cull(charactersForCulling, 0, charactersForCulling.Count, ref totalNonHullCulled);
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
                    if (!entityQuadrant.HasAnyFlag(shadowQuadrants[shadowIndex])) { continue; }

                    ref readonly Shadow shadow = ref validShadowBuffer[shadowIndex];
                    PooledLinkedListNode clipNode = clippingEdges.First;
                    if (clipNode.IsNull) { break; }

                    do
                    {
                        PooledLinkedListNode nextClipNode = clippingEdges.Next(clipNode);
                        ref readonly Segment edge = ref clippingEdges.ValueRef(clipNode);
                        int clipCount = edge.ClipFrom(shadow, edgeClipBuffer);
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

                    if (clippingEdges.Count == 0) { break; }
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

        Interlocked.Add(ref totalCulled, entitiesCulled);
    }
}
