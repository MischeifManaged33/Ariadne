using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

// General movement for enemies, pathfinding via A* and also moving straight.
[DisallowMultipleComponent]
public class EnemyMover : MonoBehaviour
{
    [Header("Movement")]
    [SerializeField, Min(0f)]
    private float speed = 2.5f;
    [SerializeField, Range(0.1f, 1f)]
    private float isometricYScale = Isometric.DefaultYScale;

    [Header("Pathing")]
    [SerializeField]
    private bool usePathfinding = true;
    [SerializeField]
    private LayerMask wallLayers;
    [Tooltip("Only used when this object has no solid collider to sweep against walls.")]
    [SerializeField, Min(0.05f)]
    private float bodyRadius = 0.3f;
    [SerializeField, Min(0.05f)]
    private float nodeReachRadius = 0.4f;
    [SerializeField, Min(0.1f)]
    private float repathInterval = 0.5f;
    [SerializeField, Min(0.1f)]
    private float repathDistance = 1.5f;

    [Header("Wall Collision")]
    [SerializeField]
    private Collider2D wallCollider;
    [SerializeField, Min(0f)]
    private float wallSkin = 0.02f;
    [SerializeField, Min(0f)]
    private float blockedGrace = 0.2f;

    public event Action<Vector2> FacingChanged;

    public bool IsMoving { get; private set; }
    // True once a move has made almost no progress against a wall for blockedGrace seconds
    public bool IsBlocked => _hasDestination && _blockedTime >= blockedGrace;
    public Vector2 Facing { get; private set; } = Vector2.down;
    public float Speed => speed;
    public float YScale => isometricYScale;

    public Vector2 Position => _body != null ? _body.position : (Vector2)transform.position;

    private readonly List<Node> _path = new();
    private Rigidbody2D _body;
    private Vector2 _destination;
    private Vector2 _pathDestination;
    private float _speedMultiplier = 1f;
    private float _nextRepathTime;
    private bool _hasDestination;
    private float _blockedTime;

    private ContactFilter2D _wallFilter;
    private readonly RaycastHit2D[] _castHits = new RaycastHit2D[8];
    private readonly Collider2D[] _overlapHits = new Collider2D[8];

    private void Reset()
    {
        wallLayers = LayerMask.GetMask("Walls");
    }

    private void Awake()
    {
        _body = GetComponent<Rigidbody2D>();

        if (wallLayers.value == 0)
            wallLayers = LayerMask.GetMask("Walls");

        if (wallCollider == null)
            wallCollider = FindSolidCollider();

        _wallFilter = new ContactFilter2D {
            useLayerMask = true,
            layerMask = wallLayers,
            useTriggers = false
        };
    }

    private Collider2D FindSolidCollider()
    {
        foreach (var candidate in GetComponents<Collider2D>()) {
            if (!candidate.isTrigger)
                return candidate;
        }

        return null;
    }

    public float GroundDistanceTo(Vector2 point) => Isometric.GroundDistance(Position, point, isometricYScale);
    
    public bool HasClearWalk(Vector2 point) => HasLineOfSight(Position, point);

    public void SetDestination(Vector2 point, float speedMultiplier = 1f)
    {
        _destination = point;
        _speedMultiplier = Mathf.Max(0f, speedMultiplier);
        _hasDestination = true;
        IsMoving = true;
    }

    public void Stop()
    {
        _hasDestination = false;
        IsMoving = false;
        _blockedTime = 0f;
        _path.Clear();
    }

    public IEnumerator Follow(Func<Vector2> destination, float stopDistance, float timeout, float speedMultiplier = 1f)
    {
        var deadline = Time.time + Mathf.Max(0f, timeout);

        while (Time.time < deadline) {
            var point = destination();

            if (GroundDistanceTo(point) <= stopDistance)
                break;

            SetDestination(point, speedMultiplier);
            yield return null;
        }

        Stop();
    }

    private void FixedUpdate()
    {
        if (!_hasDestination)
            return;

        var step = speed * _speedMultiplier * Time.fixedDeltaTime;

        if (step <= 0f)
            return;

        var position = ResolveWallOverlap(Position);
        var waypoint = NextWaypoint(position, _destination);
        var delta = waypoint - position;

        if (delta.sqrMagnitude <= 0.000001f)
            return;

        var direction = delta.normalized;
        var move = direction * Mathf.Min(step, delta.magnitude);
        var moved = Slide(position, move);

        if (moved.sqrMagnitude < move.sqrMagnitude * 0.01f)
            _blockedTime += Time.fixedDeltaTime;
        else
            _blockedTime = 0f;

        var facing = moved.sqrMagnitude > move.sqrMagnitude * 0.25f ? moved.normalized : direction;
        SetFacing(Isometric.ToGround(facing, isometricYScale).normalized);
    }

    private Vector2 Slide(Vector2 from, Vector2 move)
    {
        var position = from;

        for (var pass = 0; pass < 3 && move.sqrMagnitude > 0.00000001f; pass++) {
            var distance = move.magnitude;
            var direction = move / distance;

            if (!CastBody(position, direction, distance + wallSkin, out var hit)) {
                position += move;
                break;
            }

            var travel = Mathf.Clamp(hit.distance - wallSkin, 0f, distance);
            position += direction * travel;

            var remaining = direction * (distance - travel);
            move = remaining - Vector2.Dot(remaining, hit.normal) * hit.normal;
        }

        if ((position - from).sqrMagnitude > 0.0000000001f)
            MoveTo(position);

        return position - from;
    }

    private Vector2 ResolveWallOverlap(Vector2 position)
    {
        if (wallCollider == null || !wallCollider.enabled || wallLayers.value == 0)
            return position;

        var count = wallCollider.Overlap(_wallFilter, _overlapHits);
        var push = Vector2.zero;

        for (var i = 0; i < count; i++) {
            var wall = _overlapHits[i];
            if (wall == null || wall.transform.IsChildOf(transform))
                continue;

            var gap = wallCollider.Distance(wall);
            if (gap.isValid && gap.isOverlapped)
                push += gap.normal * (gap.distance - wallSkin);
        }

        if (push.sqrMagnitude <= 0.000001f)
            return position;

        position += push;
        MoveTo(position);
        return position;
    }

    private bool CastBody(Vector2 origin, Vector2 direction, float distance, out RaycastHit2D nearest)
    {
        nearest = default;

        if (wallLayers.value == 0)
            return false;

        var count = CastShape(origin, direction, distance);
        var found = false;

        for (var i = 0; i < count; i++) {
            var hit = _castHits[i];
            if (hit.collider == null || hit.collider.transform.IsChildOf(transform))
                continue;

            if (hit.distance <= 0.0001f && Vector2.Dot(hit.normal, direction) >= 0f)
                continue;

            if (found && hit.distance >= nearest.distance)
                continue;

            nearest = hit;
            found = true;
        }

        return found;
    }

    private int CastShape(Vector2 origin, Vector2 direction, float distance)
    {
        if (wallCollider == null || !wallCollider.enabled)
            return Physics2D.CircleCast(origin, bodyRadius, direction, _wallFilter, _castHits, distance);

        var shape = wallCollider.transform;
        var scale = shape.lossyScale;
        var absScale = new Vector2(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
        var angle = shape.eulerAngles.z;

        var centre = origin + ((Vector2)shape.TransformPoint(wallCollider.offset) - (Vector2)transform.position);

        switch (wallCollider) {
            case BoxCollider2D box: {
                var size = Vector2.Scale(box.size, absScale)
                           + Vector2.one * (box.edgeRadius * 2f * Mathf.Max(absScale.x, absScale.y));
                return Physics2D.BoxCast(centre, size, angle, direction, _wallFilter, _castHits, distance);
            }
            case CircleCollider2D circle:
                return Physics2D.CircleCast(centre, circle.radius * Mathf.Max(absScale.x, absScale.y), direction,
                    _wallFilter, _castHits, distance);
            case CapsuleCollider2D capsule:
                return Physics2D.CapsuleCast(centre, Vector2.Scale(capsule.size, absScale), capsule.direction, angle,
                    direction, _wallFilter, _castHits, distance);
            default: {
                // Polygon, composite etc.: sweep the bounding box
                var bounds = wallCollider.bounds;
                var boundsCentre = origin + ((Vector2)bounds.center - (Vector2)transform.position);
                return Physics2D.BoxCast(boundsCentre, bounds.size, 0f, direction, _wallFilter, _castHits, distance);
            }
        }
    }

    private Vector2 NextWaypoint(Vector2 position, Vector2 destination)
    {
        if (!usePathfinding || HasLineOfSight(position, destination)) {
            _path.Clear();
            return destination;
        }

        UpdatePath(position, destination);

        while (_path.Count > 0 &&
               (_path[0] == null || Vector2.Distance(position, _path[0].transform.position) <= nodeReachRadius))
            _path.RemoveAt(0);

        return _path.Count > 0 ? (Vector2)_path[0].transform.position : destination;
    }

    private void UpdatePath(Vector2 position, Vector2 destination)
    {
        if (AStarManager.instance == null)
            return;

        var drifted = (destination - _pathDestination).sqrMagnitude > repathDistance * repathDistance;
        if (!drifted && _path.Count > 0 && Time.time < _nextRepathTime)
            return;

        _nextRepathTime = Time.time + repathInterval;
        _pathDestination = destination;

        var start = AStarManager.instance.FindNearestNode(position);
        var end = AStarManager.instance.FindNearestNode(destination);

        if (start == null || end == null)
            return;

        var path = AStarManager.instance.GeneratePath(start, end);

        _path.Clear();
        if (path != null)
            _path.AddRange(path);
    }

    private bool HasLineOfSight(Vector2 from, Vector2 to)
    {
        var delta = to - from;
        var distance = delta.magnitude;

        if (distance <= 0.0001f)
            return true;

        // Same shape the body moves with, so "clear" means it actually fits
        return !CastBody(from, delta / distance, distance, out _);
    }

    private void SetFacing(Vector2 groundDirection)
    {
        if (groundDirection.sqrMagnitude <= 0.0001f)
            return;

        Facing = groundDirection;
        FacingChanged?.Invoke(Facing);
    }

    private void MoveTo(Vector2 position)
    {
        if (_body != null && _body.bodyType != RigidbodyType2D.Static)
            _body.MovePosition(position);
        else
            transform.position = new Vector3(position.x, position.y, transform.position.z);
    }

    private void OnDrawGizmosSelected()
    {
        if (_path == null || _path.Count == 0)
            return;

        Gizmos.color = Color.cyan;
        var previous = transform.position;

        foreach (var node in _path) {
            if (node == null)
                continue;

            Gizmos.DrawLine(previous, node.transform.position);
            previous = node.transform.position;
        }
    }
}
