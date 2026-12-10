using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

[RequireComponent(typeof(LineRenderer))]
public class AriadneThread : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private Transform followPoint;

    [Tooltip("Player health component implementing IDamagable.")]
    private PlayerHealth health;
    [SerializeField]
    private MonoBehaviour healthSource;

    [Header("Spool")]
    [SerializeField, Min(0.1f)]
    private float threadLength = 40f;

    [SerializeField, Min(0.01f)]
    private float pointSpacing = 0.12f;

    [SerializeField, Min(0.01f)]
    private float windingSpeed = 8f;
    [SerializeField, Min(0f)]
    private float slackLength = 0.75f;

    [SerializeField, Range(0f, 1f)]
    private float turnSmoothing = 0.6f;

    [SerializeField] private LayerMask curveBlockingLayers;
    [SerializeField, Range(0f, 1f)]
    private float rewindRefund = 0.5f;

    [SerializeField, Min(0f)]
    private float healthPerUnitRecovered = 0.5f;

    [Tooltip(
        "Disable when your existing interaction manager " +
        "calls Interact() instead."
    )]
    [SerializeField] private bool listenForE = true;

    [SerializeField, Min(0f)]
    private float rewindHoldThreshold = 0.5f;

    [SerializeField, Min(0.1f)]
    private float teleportBreakDistance = 5f;

    [SerializeField, Min(0.01f)]
    private float pickupRadius = 0.6f;

    [Header("Trail Cleanup")]
    [Tooltip("Merge overlapping passes in the display without changing spool length or tied paths.")]
    [SerializeField] private bool tidyThreadVisuals = true;
    private ThreadTrailCleanup trailCleanup;
    private readonly List<int> renderKnotIndices = new List<int>();

    [Header("Appearance")]
    [SerializeField] private Material threadMaterial;

    [SerializeField]
    private Color threadColor =
        new Color(1f, 0.15f, 0.15f, 1f);

    [SerializeField, Min(0.001f)]
    private float width = 0.045f;

    [SerializeField] private string sortingLayerName = "Default";
    [SerializeField] private int sortingOrder = 5;
    [SerializeField] private float visualZOffset = 0f;

    [SerializeField, Min(0f)]
    private float cornerRounding = 0.08f;

    [SerializeField, Range(1, 8)]
    private int cornerSamples = 3;

    [SerializeField, Min(0f)]
    private float flutterAmount = 0.02f;

    [SerializeField, Min(0.01f)]
    private float settlingTime = 0.5f;

    [SerializeField, Min(0f)]
    private float flutterSpeed = 8f;

    [SerializeField, Min(0f)]
    private float slackSag = 0.5f;

    [SerializeField, Range(2, 16)]
    private int slackSamples = 8;

    public float UsedThread => usedThread;
    private float Capacity => Mathf.Max(0f, threadLength - lostThread);

    public float RemainingThread =>
        Mathf.Max(0f, Capacity - usedThread);

    public float RemainingFraction =>
        threadLength > 0f
            ? RemainingThread / threadLength
            : 0f;

    public bool IsWinding { get; private set; }
    public bool IsOutOfThread => RemainingThread <= Epsilon;
    public bool TrailDetached => detached;
    public int ConnectionCount => knots.Count;

    public event Action<float, float> ThreadAmountChanged;

    private class ThreadKnot
    {
        public ThreadConnectionPoint point;
        public int vertexIndex;
        public float distanceFromStart;
    }

    private const float Epsilon = 0.00001f;

    private readonly List<ThreadKnot> knots =
        new List<ThreadKnot>();

    private readonly List<Vector3> points =
        new List<Vector3>();

    private readonly List<float> pointTimes =
        new List<float>();

    private readonly List<Vector3> relaxedPoints =
        new List<Vector3>();

    private readonly List<Vector3> renderPoints =
        new List<Vector3>();

    private Vector3[] renderBuffer = new Vector3[0];

    private LineRenderer line;

    private float usedThread;
    private float lostThread;
    private bool rewindPending;
    private bool externalPressed;
    private bool externalHeld;
    private bool externalReleased;
    private float rewindPressTime;
    private bool detached;
    private bool resumeAfterEmpty;
    // A start index marks a gap before this point, not a length of thread.
    private readonly List<int> trailBreaks = new List<int>();
    private readonly List<int> legacyExportBreaks = new List<int>();
    private bool hasLastFollowPosition;
    private Vector3 lastFollowPosition;

    private void Awake()
    {
        line = GetComponent<LineRenderer>();

        if (followPoint == null)
            followPoint = transform;

        ResolveHealth();
        ConfigureRenderer();
        trailCleanup = GetComponent<ThreadTrailCleanup>();
        if (trailCleanup == null) trailCleanup = gameObject.AddComponent<ThreadTrailCleanup>();

        line.positionCount = 0;

        if (curveBlockingLayers.value == 0)
            curveBlockingLayers = LayerMask.GetMask("Walls");
    }

    private void ResolveHealth()
    {
        health = healthSource as PlayerHealth;

        if (health == null && followPoint != null)
            health = followPoint.GetComponentInParent<PlayerHealth>();

        if (health == null)
            health = PlayerHealth.Current;

        if (health != null)
        {
            healthSource = health;
        }
        else
        {
            Debug.LogWarning(
                "AriadneThread: assign the player's PlayerHealth " +
                "component to Health Source.",
                this
            );
        }
    }

    private void ConfigureRenderer()
    {
        line.useWorldSpace = true;
        line.loop = false;
        line.alignment = LineAlignment.View;

        line.widthCurve =
            AnimationCurve.Linear(0f, 1f, 1f, 1f);

        line.widthMultiplier = width;
        line.startColor = threadColor;
        line.endColor = threadColor;

        line.numCapVertices = 3;
        line.numCornerVertices = 2;

        line.sortingLayerName = sortingLayerName;
        line.sortingOrder = sortingOrder;

        line.shadowCastingMode =
            UnityEngine.Rendering.ShadowCastingMode.Off;

        line.receiveShadows = false;

        if (threadMaterial != null)
            line.sharedMaterial = threadMaterial;
    }

    private Vector3 FollowPosition()
    {
        Vector3 position = followPoint.position;
        position.z += visualZOffset;
        return position;
    }

    private void Update()
    {
        if (followPoint == null)
            return;

        Vector3 position = FollowPosition();

        if (hasLastFollowPosition &&
            Vector2.Distance(lastFollowPosition, position)
                > teleportBreakDistance)
        {
            if (usedThread > Epsilon)
            {
                detached = true;
                resumeAfterEmpty = false; // Keep the existing teleport-break rule.
            }
            else
            {
                points.Clear();
                pointTimes.Clear();
                trailBreaks.Clear();
            }
        }

        lastFollowPosition = position;
        hasLastFollowPosition = true;

        UpdateInteractInput();

        if (Time.deltaTime > 0f)
        {
            if (IsWinding)
            {
                WindThread(windingSpeed * Time.deltaTime);
            }
            else
            {
                TryPickUpCutThread(position);

                if (!detached && !IsOutOfThread)
                    LayThread(position);
            }
        }

        RenderThread();
    }
    private void UpdateInteractInput()
    {
        var keyboard = listenForE ? Keyboard.current : null;

        bool pressed = externalPressed ||
            (keyboard != null && keyboard.eKey.wasPressedThisFrame);
        bool held = externalHeld ||
            (keyboard != null && keyboard.eKey.isPressed);
        bool released = externalReleased;

        externalPressed = false;
        externalReleased = false;

        if (pressed)
        {
            rewindPending = !TryTieNearest();
            rewindPressTime = Time.time;
        }

        if (held && rewindPending &&
            Time.time - rewindPressTime >= rewindHoldThreshold)
        {
            rewindPending = false;
            TryStartWinding();
        }

        if (!held && (listenForE || released))
        {
            rewindPending = false;
            StopWinding();
        }
    }

    public void PressInteract()
    {
        externalPressed = true;
        externalHeld = true;
    }

    public void ReleaseInteract()
    {
        if (!externalHeld)
            return;

        externalHeld = false;
        externalReleased = true;
    }

    public void StopWinding()
    {
        IsWinding = false;
    }

    private void TryPickUpCutThread(Vector3 position)
    {
        if (!detached || !resumeAfterEmpty || IsOutOfThread) return;

        if (points.Count > 0 &&
            Vector2.Distance(points[points.Count - 1], position) > pickupRadius)
            return;

        detached = false;
        resumeAfterEmpty = false;
    }

    private bool IsTrailBreak(int index) => trailBreaks.BinarySearch(index) >= 0;

    private void RemoveOldestThreadPoint()
    {
        points.RemoveAt(0);
        pointTimes.RemoveAt(0);
        for (int i = trailBreaks.Count - 1; i >= 0; i--)
        {
            trailBreaks[i]--;
            if (trailBreaks[i] <= 0) trailBreaks.RemoveAt(i);
        }
    }

    private void LayThread(Vector3 position)
    {
        if (points.Count == 0)
        {
            points.Add(position);
            pointTimes.Add(Time.time);
            return;
        }

        Vector3 last = points[points.Count - 1];
        position.z = last.z;

        float distance = Vector2.Distance(last, position);

        float pull = distance - slackLength;

        if (pull < pointSpacing)
            return;

        float length = Mathf.Min(
            pull,
            RemainingThread
        );

        if (length <= Epsilon)
            return;

        float laid = LayAlongTurn(last, position, distance, length);

        usedThread = Mathf.Min(
            Capacity,
            usedThread + laid
        );

        if (IsOutOfThread)
        {
            detached = true;
            resumeAfterEmpty = true;
        }

        NotifyAmountChanged();
    }

    private const int TurnCurveSteps = 24;
    private readonly Vector3[] turnCurve = new Vector3[TurnCurveSteps + 1];

    private bool TryGetTrailHeading(out Vector2 heading)
    {
        heading = Vector2.zero;
        int lastIndex = points.Count - 1;
        if (lastIndex < 1 || IsKnotVertex(lastIndex) || IsTrailBreak(lastIndex))
            return false;

        Vector3 end = points[lastIndex];
        for (int i = lastIndex - 1; i >= 0; i--)
        {
            Vector2 offset = end - points[i];
            if (offset.sqrMagnitude >= pointSpacing * pointSpacing || i == 0)
            {
                if (offset.sqrMagnitude <= Epsilon) return false;
                heading = offset.normalized;
                return true;
            }
            if (IsTrailBreak(i) || IsKnotVertex(i)) return false;
        }
        return false;
    }

    private float LayAlongTurn(Vector3 last, Vector3 target, float distance, float length)
    {
        Vector3 control = last;
        Vector2 heading = Vector2.zero;
        bool curved = turnSmoothing > 0f && TryGetTrailHeading(out heading);
        if (curved)
            control = last + (Vector3)(heading * distance * turnSmoothing * 0.5f);

        for (int i = 0; i <= TurnCurveSteps; i++)
        {
            float t = (float)i / TurnCurveSteps;
            turnCurve[i] = curved
                ? (1f - t) * (1f - t) * last + 2f * (1f - t) * t * control + t * t * target
                : Vector3.Lerp(last, target, t);
            turnCurve[i].z = last.z;
        }

        if (curved && curveBlockingLayers.value != 0)
        {
            for (int i = 1; i <= TurnCurveSteps; i++)
            {
                if (Physics2D.Linecast(turnCurve[i - 1], turnCurve[i], curveBlockingLayers).collider != null)
                {
                    for (int j = 0; j <= TurnCurveSteps; j++)
                        turnCurve[j] = Vector3.Lerp(last, target, (float)j / TurnCurveSteps);
                    break;
                }
            }
        }

        // Walk the curve, adding a point every pointSpacing of arc length.
        float laid = 0f;
        float sinceLastPoint = 0f;
        for (int i = 1; i <= TurnCurveSteps && laid < length - Epsilon; i++)
        {
            Vector3 a = turnCurve[i - 1];
            Vector3 b = turnCurve[i];
            float segment = Vector2.Distance(a, b);
            if (segment <= Epsilon) continue;

            float take = Mathf.Min(segment, length - laid);
            float used = 0f;
            while (sinceLastPoint + (take - used) >= pointSpacing)
            {
                used += pointSpacing - sinceLastPoint;
                points.Add(Vector3.Lerp(a, b, used / segment));
                pointTimes.Add(Time.time);
                sinceLastPoint = 0f;
            }
            sinceLastPoint += take - used;
            laid += take;

            if (laid >= length - Epsilon && sinceLastPoint > Epsilon)
            {
                points.Add(Vector3.Lerp(a, b, take / segment));
                pointTimes.Add(Time.time);
            }
        }

        return laid;
    }

    // Call this from your existing interaction manager if needed.
    public void Interact()
    {
        if (IsWinding || TryTieNearest())
            return;

        TryStartWinding();
    }

    private bool TryTieNearest()
    {
        if (IsWinding)
            return false;

        ThreadConnectionPoint point =
            ThreadConnectionPoint.FindNearestAvailable(
                FollowPosition()
            );

        if (point == null)
            return false;

        TryTieAt(point);
        return true;
    }

    public bool TryTieAt(ThreadConnectionPoint connection)
    {
        if (connection == null ||
            IsWinding ||
            connection.IsTied ||
            !connection.IsInRange(FollowPosition()))
        {
            return false;
        }

        if (detached)
        {
            Debug.Log(
                "Recover the detached/empty trail " +
                "before tying a new connection.",
                this
            );

            return false;
        }

        if (points.Count == 0)
        {
            points.Add(FollowPosition());
            pointTimes.Add(Time.time);
        }

        Vector3 last = points[points.Count - 1];

        Vector3 target = connection.Position;
        target.z = last.z;

        float length = Vector2.Distance(last, target);

        if (length > RemainingThread + Epsilon)
        {
            Debug.Log(
                "Not enough thread to reach this connection point. " +
                "Wind some thread back first.",
                this
            );

            return false;
        }

        if (!connection.TryAttach(this))
            return false;

        if (length > Epsilon)
        {
            points.Add(target);
            pointTimes.Add(Time.time);

            usedThread = Mathf.Min(
                Capacity,
                usedThread + length
            );
        }

        knots.Add(new ThreadKnot
        {
            point = connection,
            vertexIndex = points.Count - 1,
            distanceFromStart = usedThread
        });

        if (IsOutOfThread)
        {
            detached = true;
            resumeAfterEmpty = true;
        }

        NotifyAmountChanged();

        return true;
    }

    public bool TryStartWinding()
    {
        if (IsWinding || usedThread <= Epsilon)
            return false;

        IsWinding = true;
        return true;
    }

    public void ForgetConnection(ThreadConnectionPoint point)
    {
        for (int i = knots.Count - 1; i >= 0; i--)
        {
            if (knots[i].point == point)
                knots.RemoveAt(i);
        }
    }

    private bool IsKnotVertex(int index)
    {
        foreach (ThreadKnot knot in knots)
        {
            if (knot.point != null &&
                knot.point.Owner == this &&
                knot.vertexIndex == index)
            {
                return true;
            }
        }

        return false;
    }

    private void ReleaseRewoundConnections()
    {
        for (int i = knots.Count - 1; i >= 0; i--)
        {
            ThreadKnot knot = knots[i];

            // Arriving at a knot keeps it connected.
            // Moving past its recorded distance releases it.
            if (knot.point != null &&
                usedThread >= knot.distanceFromStart - Epsilon)
            {
                continue;
            }

            knots.RemoveAt(i);

            if (knot.point != null)
                knot.point.Detach(this);
        }
    }

    private void BreakAllConnections()
    {
        while (knots.Count > 0)
        {
            ThreadKnot knot = knots[knots.Count - 1];
            knots.RemoveAt(knots.Count - 1);

            if (knot.point != null)
                knot.point.Detach(this);
        }
    }

    private void WindThread(float budget)
    {
        float recovered = 0f;
        int removedVertices = 0;

        // Recover the oldest end first, moving toward the player.
        while (budget > Epsilon && points.Count > 1)
        {
            if (IsTrailBreak(1))
            {
                // A gap is neither recoverable thread nor healing credit.
                RemoveOldestThreadPoint();
                removedVertices++;
                continue;
            }
            float segment = Vector2.Distance(points[0], points[1]);

            if (segment <= Epsilon)
            {
                RemoveOldestThreadPoint();
                removedVertices++;
                continue;
            }

            float amount = Mathf.Min(budget, segment);

            if (amount >= segment)
            {
                RemoveOldestThreadPoint();
                removedVertices++;
            }
            else
            {
                points[0] = Vector3.Lerp(
                    points[0],
                    points[1],
                    amount / segment
                );
            }

            recovered += amount;
            budget -= amount;
        }

        recovered = Mathf.Min(recovered, usedThread);
        usedThread = Mathf.Max(0f, usedThread - recovered);

        lostThread += recovered * (1f - rewindRefund);

        ReleaseRewoundConnections(recovered, removedVertices);

        if (recovered > 0f)
        {
            if (health == null)
                ResolveHealth();

            if (health != null && health.CurrentHealth > 0f)
                health.Heal(recovered * healthPerUnitRecovered);

            NotifyAmountChanged();
        }

        if (points.Count <= 1 || usedThread <= Epsilon)
        {
            BreakAllConnections();

            points.Clear();
            pointTimes.Clear();
            trailBreaks.Clear();

            usedThread = 0f;
            detached = false;
            resumeAfterEmpty = false;
            IsWinding = false;

            NotifyAmountChanged();
        }
    }

    private void ReleaseRewoundConnections(
        float recovered,
        int removedVertices)
    {
        for (int i = knots.Count - 1; i >= 0; i--)
        {
            ThreadKnot knot = knots[i];

            // Update the knot relative to the remaining thread.
            knot.distanceFromStart -= recovered;
            knot.vertexIndex -= removedVertices;

            // Keep the connection until winding passes its location.
            if (knot.point != null && knot.vertexIndex >= 0 &&
                knot.distanceFromStart >= -Epsilon)
            {
                continue;
            }

            knots.RemoveAt(i);

            if (knot.point != null)
            {
                knot.point.Detach(this);
            }
        }
    }

    public void ResetSpool()
    {
        BreakAllConnections();

        points.Clear();
        pointTimes.Clear();
        trailBreaks.Clear();

        usedThread = 0f;
        detached = false;
        resumeAfterEmpty = false;
        IsWinding = false;
        hasLastFollowPosition = false;

        if (line != null)
            line.positionCount = 0;
        if (trailCleanup != null) trailCleanup.Clear();

        NotifyAmountChanged();
    }

    private void NotifyAmountChanged()
    {
        ThreadAmountChanged?.Invoke(
            RemainingThread,
            threadLength
        );
    }

    private void RenderThread()
    {
        bool tidy = tidyThreadVisuals && trailCleanup != null && trailCleanup.isActiveAndEnabled;
        // Separate runs still require separate render sections if visual
        // simplification is switched off. The helper owns that renderer pool.
        bool renderSeparateRuns = trailBreaks.Count > 0 && trailCleanup != null;
        bool useHelper = tidy || renderSeparateRuns;
        bool drawSlack = HasSlackTail();
        if (points.Count == 0 || (points.Count < 2 && !drawSlack))
        {
            line.positionCount = 0;
            if (trailCleanup != null) trailCleanup.Clear();
            return;
        }
        if (!useHelper && trailCleanup != null) trailCleanup.Clear();

        relaxedPoints.Clear();

        for (int i = 0; i < points.Count; i++)
        {
            Vector3 point = points[i];

            if (i > 0 &&
                i < points.Count - 1 &&
                !IsKnotVertex(i) && !IsTrailBreak(i) && !IsTrailBreak(i + 1))
            {
                Vector2 tangent =
                    points[i + 1] - points[i - 1];

                if (tangent.sqrMagnitude > Epsilon)
                {
                    tangent.Normalize();

                    Vector3 sideways = new Vector3(
                        -tangent.y,
                        tangent.x,
                        0f
                    );

                    float age = Mathf.Max(
                        0f,
                        Time.time - pointTimes[i]
                    );

                    float motion =
                        Mathf.Sin(
                            Time.time * flutterSpeed +
                            pointTimes[i] * 11f
                        )
                        * flutterAmount
                        * Mathf.Exp(
                            -age / Mathf.Max(0.01f, settlingTime)
                        );

                    point += sideways * motion * (tidy ? trailCleanup.FlutterMultiplier : 1f);
                }
            }

            relaxedPoints.Add(point);
        }

        if (drawSlack)
            AppendSlackTail(relaxedPoints);

        if (useHelper)
        {
            renderKnotIndices.Clear();
            foreach (ThreadKnot knot in knots)
                if (knot.point != null && knot.point.Owner == this)
                    renderKnotIndices.Add(knot.vertexIndex);
            trailCleanup.Render(relaxedPoints, renderKnotIndices, line, cornerRounding, cornerSamples,
                trailBreaks, tidy);
            return;
        }

        renderPoints.Clear();
        renderPoints.Add(relaxedPoints[0]);

        for (int i = 1; i < relaxedPoints.Count - 1; i++)
        {
            Vector3 previous = relaxedPoints[i - 1];
            Vector3 point = relaxedPoints[i];
            Vector3 next = relaxedPoints[i + 1];

            float before =
                Vector3.Distance(previous, point);

            float after =
                Vector3.Distance(point, next);

            // A tied vertex must stay exactly on its connection.
            if (IsKnotVertex(i) ||
                cornerRounding <= 0f ||
                before <= Epsilon ||
                after <= Epsilon)
            {
                renderPoints.Add(point);
                continue;
            }

            Vector3 entry = Vector3.Lerp(
                point,
                previous,
                Mathf.Min(0.45f, cornerRounding / before)
            );

            Vector3 exit = Vector3.Lerp(
                point,
                next,
                Mathf.Min(0.45f, cornerRounding / after)
            );

            renderPoints.Add(entry);

            int samples = Mathf.Max(1, cornerSamples);

            for (int sample = 1; sample <= samples; sample++)
            {
                float t = (float)sample / samples;

                renderPoints.Add(
                    (1f - t) * (1f - t) * entry +
                    2f * (1f - t) * t * point +
                    t * t * exit
                );
            }
        }

        renderPoints.Add(
            relaxedPoints[relaxedPoints.Count - 1]
        );

        if (renderBuffer.Length < renderPoints.Count)
        {
            renderBuffer = new Vector3[
                Mathf.NextPowerOfTwo(renderPoints.Count)
            ];
        }

        renderPoints.CopyTo(renderBuffer);

        line.positionCount = renderPoints.Count;
        line.SetPositions(renderBuffer);
    }

    private bool HasSlackTail() =>
        points.Count > 0 && !detached && !IsWinding && !IsOutOfThread && followPoint != null;

    private void AppendSlackTail(List<Vector3> destination)
    {
        Vector3 start = destination[destination.Count - 1];
        Vector3 end = FollowPosition();
        end.z = start.z;

        float distance = Vector2.Distance(start, end);
        if (distance <= Epsilon && slackLength <= Epsilon)
            return;

        float looseness = Mathf.Max(0f, slackLength * slackLength - distance * distance);
        float sag = Mathf.Sqrt(looseness) * 0.5f * slackSag;

        Vector3 lead = Vector3.zero;
        if (turnSmoothing > 0f && TryGetTrailHeading(out Vector2 heading))
            lead = (Vector3)(heading * distance * turnSmoothing * 0.5f);

        Vector3 droop = Vector3.down * (sag * 4f / 3f);
        Vector3 c1 = start + lead + droop;
        Vector3 c2 = Vector3.Lerp(end, start, 1f / 3f) + droop;

        int samples = Mathf.Max(2, slackSamples);
        for (int i = 1; i <= samples; i++)
        {
            float t = (float)i / samples;
            float u = 1f - t;
            destination.Add(
                u * u * u * start +
                3f * u * u * t * c1 +
                3f * u * t * t * c2 +
                t * t * t * end
            );
        }
    }

    // Legacy flat export kept for existing callers. New shifting code uses
    // CopyProtectedPath, because a single polyline cannot describe real gaps.
    public void CopyTiedPath(List<Vector3> destination)
    {
        CopyProtectedPath(destination, legacyExportBreaks);
    }

    public void CopyProtectedPath(List<Vector3> destination, List<int> breakIndices)
    {
        destination.Clear();
        breakIndices.Clear();
        if (points.Count == 0) return;
        destination.AddRange(points);
        breakIndices.AddRange(trailBreaks);
        // Include only the current run's short, live tail.
        if (!detached && !IsWinding && !IsOutOfThread && followPoint != null)
        {
            Vector3 last = points[points.Count - 1];
            Vector3 end = FollowPosition();
            end.z = last.z;
            float distance = Vector2.Distance(last, end);
            if (distance > Epsilon)
                destination.Add(Vector3.Lerp(last, end, Mathf.Min(1f, RemainingThread / distance)));
        }
    }

    private void OnDestroy()
    {
        BreakAllConnections();
    }

    public void AddThread(float amount)
    {
        if (amount <= 0f ||
            float.IsNaN(amount) ||
            float.IsInfinity(amount))
            return;

        threadLength += amount;

        NotifyAmountChanged();
    }

    private void OnValidate()
    {
        threadLength = Mathf.Max(0.1f, threadLength);
        pointSpacing = Mathf.Max(0.01f, pointSpacing);
        pickupRadius = Mathf.Max(0.01f, pickupRadius);
        windingSpeed = Mathf.Max(0.01f, windingSpeed);

        healthPerUnitRecovered =
            Mathf.Max(0f, healthPerUnitRecovered);
    }
}