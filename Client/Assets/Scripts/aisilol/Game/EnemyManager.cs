using System.Collections.Generic;
using aisilol.Common;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace aisilol.Game
{
    internal struct EnemyDamage
    {
        public int index;
        public float amount;
    }

    // Enemy는 GameObject 없이 위치/속도/체력 데이터로만 관리하고, GPU Instancing으로 일괄 렌더링
    // Enemy Prefab은 Mesh / Material / Scale / 능력치를 읽어오는 템플릿으로만 사용
    //
    // Update     : 생성 → 격자 구성 Job → 이동 / 플레이어 접촉 Job 예약. 다른 시스템도 격자를 읽는 Job을 이어서 예약
    // LateUpdate : 모든 Job 완료 → 위치 버퍼 교체 → 데미지 적용 / 사망 제거 → 렌더링
    public class EnemyManager : MonoBehaviour
    {
        private const float MaxSpawnDistance = 200;     // 크게 줌 아웃하거나 지평선이 보이는 경우 무한히 멀어지지 않도록 제한하는 최대 거리. 이 경우 화면 안에서 생성될 수 있음
        private const int InitialCapacity = 1024;
        private const int JobBatchCount = 64;
        private const float FpsSmoothingTime = 0.5f;    // 평균 FPS 계산에 반영하는 시간(초). 순간적인 끊김으로 생성이 멈추지 않도록 완만하게
        private const float SeparationSpeed = 1;        // 완전히 겹쳤을 때 서로 밀어내는 속도(m/s)
        // 밀집 지역에서 셀 1개당 확인하는 이웃 수 제한. 전체 수로 제한하면 먼저 방문하는 셀(-X, -Z 쪽)만 반영되어 +X, +Z 쪽으로 밀려남
        private const int MaxSeparationNeighborsPerCell = 4;
        internal const float HitFlashDuration = 0.1f;   // 피격 후 색이 바뀌어 보이는 시간(초)

        // 렌더링 그룹. 피격 중인 Enemy는 같은 Mesh에 피격 색 Material로 렌더링
        internal const int NormalGroup = 0;
        internal const int HitGroup = 1;
        private static readonly Color HitFlashColor = new(1f, 0.45f, 0.45f);

        private GameObject _player;
        private Camera _gameCamera;
        private InstancedMesh _mesh;
        private InstanceRenderer _renderer;
        private Material _hitMaterial;

        private Vector2 _speedRange;
        private float _maxHealth;
        private float _halfHeight;
        private float _radius;
        private float _contactRadius;
        private float _stopDistance;
        private float _inverseCellSize;

        // GPU 렌더링 시 걷는 것처럼 튀어 오르며 찌그러짐
        private static readonly VertexAnimation EnemyAnimation = new() { speed = 12, hop = 0.12f, squash = 0.12f };

        private static readonly Vector3[] ViewportCorners = { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0), };

        // 이동 Job은 _positions(이번 프레임 시작 위치)를 읽고 _nextPositions에 기록. 이웃 위치를 읽는 동안 덮어쓰지 않기 위한 이중 버퍼
        private NativeList<float3> _positions;
        private NativeList<float3> _nextPositions;
        private NativeList<float> _speeds;
        private NativeList<float> _healths;
        private NativeList<float> _hitTimers;   // 피격 후 남은 색 변경 시간. 0이면 원래 색
        private NativeList<int> _groups;        // 렌더링 그룹. NormalGroup / HitGroup
        private NativeList<Matrix4x4> _matrices;
        private NativeParallelMultiHashMap<int2, int> _grid;
        private NativeQueue<EnemyDamage> _damageQueue;
        private NativeReference<int> _contactCount;
        private NativeList<float3> _deathPositions;     // 이번 프레임 LateUpdate에서 사망한 Enemy 위치
        private NativeReference<int> _killCount;
        private readonly List<EnemyDamage> _pendingDamages = new();

        private JobHandle _gridHandle;
        private JobHandle _jobHandle;   // 이 시스템과 외부 시스템이 이번 프레임에 예약한 Job 전체
        private JobHandle _damageHandle;    // 이번 프레임에 데미지 큐에 기록하는 Job. 동시에 기록하지 않도록 순서대로 연결

        private float _spawnEnemyDistance;
        private float _spawnAccumulator;
        private float _averageFrameTime;

        // Job이 실행 중일 때도 읽을 수 있도록 NativeList 길이 대신 별도로 관리
        public int EnemyCount { get; private set; }
        public int KillCount { get; private set; }
        public int ContactCount { get; private set; }   // 플레이어와 닿아 있는 Enemy 수
        public float ContactDamage { get; private set; }
        public int ExperiencePerKill { get; private set; }

        public float SpawnPerSecond { get; set; } = 60;
        public float HealthMultiplier { get; set; } = 1;

        // 평균 FPS가 이 값보다 낮으면 생성 중지. Enemy 수는 고정 상한 없이 기기 성능에 맞춰 정해짐
        public float MinSpawnFps { get; set; } = 60;

        // 한 프레임에 생성하는 최대 수. 초당 생성 수가 커져도 한 프레임에 몰려 생성되지 않음
        public int MaxSpawnPerFrame { get; set; } = 100;
        public float AverageFps => _averageFrameTime > 0 ? 1 / _averageFrameTime : float.PositiveInfinity;
        public bool IsSpawnThrottled => AverageFps < MinSpawnFps;

        internal bool IsReady => _positions.IsCreated;

        // 이번 프레임의 격자가 예약되어 있는지. true인 동안만 Positions / Grid를 읽는 Job을 예약할 수 있음
        internal bool IsGridScheduled { get; private set; }
        internal NativeArray<float3> Positions => _positions.AsArray();
        internal NativeParallelMultiHashMap<int2, int> Grid => _grid;
        internal JobHandle GridHandle => _gridHandle;
        internal float InverseCellSize => _inverseCellSize;
        internal float Radius => _radius;
        // 시야 판정에 사용할 카메라. 컬링을 끄면 null을 반환해 모든 Instance를 렌더링
        internal Camera CullingCamera => UseCulling ? _gameCamera : null;

        public bool UseCulling { get; set; } = true;

        // GPU 렌더링(Compute Shader 컬링 + RenderMeshIndirect). 투사체 / 드롭도 같은 설정을 따름. 지원하지 않으면 CPU 경로
        public bool UseGpuRendering { get; set; } = true;
        public bool IsGpuRendering => _renderer != null && _renderer.IsGpuActive;

        // 플레이어에서 Enemy가 생성되는 거리. 화면 모서리까지의 거리, 최대 200m
        internal float SpawnDistance => _spawnEnemyDistance;
        public int VisibleCount => _renderer?.VisibleCount ?? 0;
        internal NativeQueue<EnemyDamage>.ParallelWriter DamageWriter => _damageQueue.AsParallelWriter();

        // DamageWriter를 쓰는 Job은 이 핸들 뒤에 예약하고 AddDamageWriter로 등록. 격자 구성 Job도 포함
        internal JobHandle DamageDependency => JobHandle.CombineDependencies(_gridHandle, _damageHandle);

        // 다음 LateUpdate 전까지 유효. 드롭 생성에 사용
        internal NativeArray<float3> DeathPositions => _deathPositions.AsArray();

        public void Initialize(GameObject player, GameCamera gameCamera, GameObject enemyPrefab)
        {
            if (!Utility.IsValid(player, this))
                return;

            if (!Utility.IsValid(gameCamera, this))
                return;

            if (!Utility.IsValid(enemyPrefab, this))
                return;

            if (!Utility.TryGetComponent<Camera>(gameCamera.gameObject, out var cameraComponent, this))
                return;

            if (!InstancedMesh.TryCreate(enemyPrefab, out var mesh))
                return;

            if (!Utility.TryGetComponent<Enemy>(enemyPrefab, out var enemy, enemyPrefab))
                return;

            _halfHeight = mesh.Size.y * 0.5f;
            if (_halfHeight <= 0)
            {
                Log.Error($"Enemy의 높이가 0 입니다. [Size : {mesh.Size}]", enemyPrefab);
                return;
            }

            _mesh = mesh;
            _speedRange = enemy.moveSpeed;
            _maxHealth = enemy.maxHealth;
            ContactDamage = enemy.contactDamage;
            ExperiencePerKill = enemy.experience;

            // 셀 크기는 Enemy 지름. 밀어내기 검색 범위(지름)가 주변 셀 안에 들어옴
            _radius = Mathf.Max(mesh.Size.x, mesh.Size.z) * 0.5f;
            _inverseCellSize = 1 / Mathf.Max(_radius * 2, 0.01f);

            var playerRadius = 0f;
            if (player.TryGetComponent<MeshFilter>(out var playerMeshFilter) && playerMeshFilter.sharedMesh)
            {
                var playerSize = Vector3.Scale(playerMeshFilter.sharedMesh.bounds.size, player.transform.localScale);
                playerRadius = Mathf.Max(playerSize.x, playerSize.z) * 0.5f;
            }

            // 접촉 판정 거리보다 조금 안쪽까지 다가와서 멈춤
            _contactRadius = _radius + playerRadius;
            _stopDistance = _contactRadius * 0.8f;

            _player = player;

            _gameCamera = cameraComponent;
            _positions = new NativeList<float3>(InitialCapacity, Allocator.Persistent);
            _nextPositions = new NativeList<float3>(InitialCapacity, Allocator.Persistent);
            _speeds = new NativeList<float>(InitialCapacity, Allocator.Persistent);
            _healths = new NativeList<float>(InitialCapacity, Allocator.Persistent);
            _hitTimers = new NativeList<float>(InitialCapacity, Allocator.Persistent);
            _groups = new NativeList<int>(InitialCapacity, Allocator.Persistent);
            _matrices = new NativeList<Matrix4x4>(InitialCapacity, Allocator.Persistent);
            _grid = new NativeParallelMultiHashMap<int2, int>(InitialCapacity, Allocator.Persistent);
            _damageQueue = new NativeQueue<EnemyDamage>(Allocator.Persistent);
            _contactCount = new NativeReference<int>(Allocator.Persistent);
            _deathPositions = new NativeList<float3>(InitialCapacity, Allocator.Persistent);
            _killCount = new NativeReference<int>(Allocator.Persistent);
            _hitMaterial = new Material(mesh.Material) { name = $"{mesh.Material.name}_Hit" };
            _hitMaterial.SetColor("_BaseColor", HitFlashColor);
            _hitMaterial.SetColor("_Color", HitFlashColor);
            _renderer = new InstanceRenderer(EnemyAnimation, _mesh, _mesh.WithMaterial(_hitMaterial));
        }

        // 메인 스레드에서 데미지 예약. LateUpdate에서 Job이 기록한 데미지와 함께 적용
        internal void QueueDamage(int index, float amount)
        {
            _pendingDamages.Add(new EnemyDamage { index = index, amount = amount });
        }

        // 격자를 읽는 외부 Job. LateUpdate에서 함께 완료한 뒤 데미지를 적용
        internal void AddDependency(JobHandle handle)
        {
            _jobHandle = JobHandle.CombineDependencies(_jobHandle, handle);
        }

        // DamageDependency 뒤에 예약한 데미지 기록 Job. 다음 기록 Job은 이 Job 뒤에 실행
        internal void AddDamageWriter(JobHandle handle)
        {
            _damageHandle = handle;
            AddDependency(handle);
        }

        private void Update()
        {
            if (!_positions.IsCreated || !_player)
                return;

            UpdateAverageFrameTime(Time.unscaledDeltaTime);
            Spawn();

            var count = _positions.Length;
            var positions = _positions.AsArray();
            var playerPosition = (float3)_player.transform.position;

            _grid.Clear();
            if (_grid.Capacity < count)
                _grid.Capacity = count;

            _gridHandle = new SpatialGrid.BuildJob
            {
                positions = positions,
                grid = _grid.AsParallelWriter(),
                inverseCellSize = _inverseCellSize,
            }.Schedule(count, JobBatchCount);

            var moveHandle = new MoveJob
            {
                positions = positions,
                speeds = _speeds.AsArray(),
                grid = _grid,
                nextPositions = _nextPositions.AsArray(),
                matrices = _matrices.AsArray(),
                hitTimers = _hitTimers.AsArray(),
                groups = _groups.AsArray(),
                inverseCellSize = _inverseCellSize,
                separationRadius = _radius * 2,
                target = playerPosition,
                stopDistance = _stopDistance,
                rotation = _mesh.Rotation,
                scale = _mesh.Scale,
                deltaTime = Time.deltaTime,
            }.Schedule(count, JobBatchCount, _gridHandle);

            var contactHandle = new ContactJob
            {
                positions = positions,
                grid = _grid,
                inverseCellSize = _inverseCellSize,
                center = playerPosition.xz,
                radius = _contactRadius,
                result = _contactCount,
            }.Schedule(_gridHandle);

            _jobHandle = JobHandle.CombineDependencies(_jobHandle, moveHandle, contactHandle);
            IsGridScheduled = true;
        }

        private void LateUpdate()
        {
            _jobHandle.Complete();
            _jobHandle = default;
            _damageHandle = default;

            if (!_positions.IsCreated)
                return;

            if (IsGridScheduled)
            {
                (_positions, _nextPositions) = (_nextPositions, _positions);
                ContactCount = _contactCount.Value;
                IsGridScheduled = false;
            }

            ApplyDamages();

            _renderer.UseGpu = UseGpuRendering;
            _renderer.Render(_matrices.AsArray(), _groups.AsArray(), CullingCamera);
        }

        private void OnDestroy()
        {
            _jobHandle.Complete();
            EnemyCount = 0;

            if (_positions.IsCreated)
                _positions.Dispose();

            if (_nextPositions.IsCreated)
                _nextPositions.Dispose();

            if (_speeds.IsCreated)
                _speeds.Dispose();

            if (_healths.IsCreated)
                _healths.Dispose();

            if (_hitTimers.IsCreated)
                _hitTimers.Dispose();

            if (_groups.IsCreated)
                _groups.Dispose();

            if (_matrices.IsCreated)
                _matrices.Dispose();

            if (_grid.IsCreated)
                _grid.Dispose();

            if (_damageQueue.IsCreated)
                _damageQueue.Dispose();

            if (_contactCount.IsCreated)
                _contactCount.Dispose();

            if (_deathPositions.IsCreated)
                _deathPositions.Dispose();

            if (_killCount.IsCreated)
                _killCount.Dispose();

            _renderer?.Dispose();
            _renderer = null;

            if (_hitMaterial)
                Destroy(_hitMaterial);
        }

        // 모든 데미지를 먼저 적용한 뒤 사망한 Enemy를 제거. 데미지의 인덱스는 제거 전 기준
        private void ApplyDamages()
        {
            foreach (var damage in _pendingDamages)
                _damageQueue.Enqueue(damage);

            _pendingDamages.Clear();

            new ApplyDamageJob
            {
                damages = _damageQueue,
                positions = _positions,
                nextPositions = _nextPositions,
                speeds = _speeds,
                healths = _healths,
                hitTimers = _hitTimers,
                groups = _groups,
                matrices = _matrices,
                deathPositions = _deathPositions,
                hitFlashDuration = HitFlashDuration,
                killCount = _killCount,
            }.Run();

            KillCount = _killCount.Value;
            EnemyCount = _positions.Length;
        }

        private void Spawn()
        {
            // 첫 프레임은 Spawn 거리 계산만 수행
            // 카메라 회전 / 줌 / 이동에 맞추도록 매 프레임 다시 계산. 첫 프레임에는 카메라가 아직 플레이어를 보지 않아 최대 거리가 나올 수 있음
            var firstFrame = _spawnEnemyDistance <= 0;
            CalcSpawnEnemyDistance();
            if (firstFrame)
                return;

            // 프레임 속도와 관계없이 초당 생성 수를 유지하도록 소수점 이하는 다음 프레임으로 이월
            // FPS가 기준 아래면 생성하지 않고, 밀린 생성 수도 쌓지 않음
            if (IsSpawnThrottled)
            {
                _spawnAccumulator = 0;
                return;
            }

            // 상한을 넘은 생성 수는 이월하지 않고 버림. 생성 수가 매우 커도 int 변환이 넘치지 않도록 누적 전에 제한
            var maxCount = Mathf.Max(0, MaxSpawnPerFrame);
            var accumulated = _spawnAccumulator + SpawnPerSecond * Time.deltaTime;
            if (!float.IsFinite(accumulated) || accumulated > maxCount)
            {
                _spawnAccumulator = 0;
                accumulated = maxCount;
            }

            var count = (int)accumulated;
            _spawnAccumulator = Mathf.Max(0, accumulated - count);

            var health = _maxHealth * HealthMultiplier;

            for (var index = 0; index < count; index++)
            {
                var position = CalcSpawnPosition();
                _positions.Add(position);
                _nextPositions.Add(position);
                _speeds.Add(UnityEngine.Random.Range(_speedRange.x, _speedRange.y));
                _healths.Add(health);
                _hitTimers.Add(0);
                _groups.Add(NormalGroup);
                _matrices.Add(default);    // MoveJob에서 매 프레임 채움
            }

            EnemyCount = _positions.Length;
        }

        // 실제 경과 시간 기준 지수 이동 평균. timeScale의 영향을 받지 않음
        private void UpdateAverageFrameTime(float frameTime)
        {
            if (frameTime <= 0)
                return;

            if (_averageFrameTime <= 0)
            {
                _averageFrameTime = frameTime;
                return;
            }

            var weight = 1 - Mathf.Exp(-frameTime / FpsSmoothingTime);
            _averageFrameTime = Mathf.Lerp(_averageFrameTime, frameTime, weight);
        }

        private void CalcSpawnEnemyDistance()
        {
            var origin = _player.transform.position;
            origin.y = _halfHeight;

            _spawnEnemyDistance = CalcMaxSpawnDistance(origin);
        }

        // 플레이어 기준 랜덤 방향으로, 최대 Spawn 거리만큼 떨어진 지점을 반환
        private Vector3 CalcSpawnPosition()
        {
            var angle = UnityEngine.Random.Range(0, Mathf.PI * 2);
            var direction = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));

            var origin = _player.transform.position;
            origin.y = _halfHeight;

            return origin + direction * _spawnEnemyDistance;
        }

        // 화면 영역 중 플레이어에게서 가장 먼 지점까지의 거리. 이 거리 밖은 어느 방향이든 화면 밖
        // 화면 영역은 볼록 사각형이므로 가장 먼 지점은 화면 네 모서리 중 하나
        private float CalcMaxSpawnDistance(Vector3 origin)
        {
            var maxSqrDistance = 0f;

            var plane = new Plane(Vector3.up, origin);

            foreach (var corner in ViewportCorners)
            {
                var ray = _gameCamera.ViewportPointToRay(corner);

                // 평면에 닿지 않는 모서리(지평선 위)는 최대 거리까지 보이는 것으로 간주
                if (!plane.Raycast(ray, out var enter))
                    return MaxSpawnDistance;

                var offset = ray.GetPoint(enter) - origin;
                offset.y = 0;
                maxSqrDistance = Mathf.Max(maxSqrDistance, offset.sqrMagnitude);
            }

            return Mathf.Min(Mathf.Sqrt(maxSqrDistance), MaxSpawnDistance);
        }

        // 데미지 큐를 비우며 체력을 깎고, 사망한 Enemy를 swap-back으로 제거. 이미 사망했거나 범위 밖 인덱스는 무시
        // 살아남은 피격 Enemy는 피격 색 시간을 다시 채우고 바로 피격 그룹으로 렌더링
        [BurstCompile]
        internal struct ApplyDamageJob : IJob
        {
            public NativeQueue<EnemyDamage> damages;
            public NativeList<float3> positions;
            public NativeList<float3> nextPositions;
            public NativeList<float> speeds;
            public NativeList<float> healths;
            public NativeList<float> hitTimers;
            public NativeList<int> groups;
            public NativeList<Matrix4x4> matrices;
            public NativeList<float3> deathPositions;
            public NativeReference<int> killCount;
            public float hitFlashDuration;

            public void Execute()
            {
                deathPositions.Clear();
                var anyDead = false;

                while (damages.TryDequeue(out var damage))
                {
                    if ((uint)damage.index >= (uint)healths.Length)
                        continue;

                    var health = healths[damage.index];
                    if (health <= 0)
                        continue;

                    health -= damage.amount;
                    healths[damage.index] = health;
                    hitTimers[damage.index] = hitFlashDuration;
                    groups[damage.index] = HitGroup;
                    anyDead |= health <= 0;
                }

                if (!anyDead)
                    return;

                // 뒤에서부터 제거하면 끝에서 옮겨 온 Enemy는 이미 확인한 Enemy
                for (var index = healths.Length - 1; index >= 0; --index)
                {
                    if (healths[index] > 0)
                        continue;

                    deathPositions.Add(positions[index]);
                    positions.RemoveAtSwapBack(index);
                    nextPositions.RemoveAtSwapBack(index);
                    speeds.RemoveAtSwapBack(index);
                    healths.RemoveAtSwapBack(index);
                    hitTimers.RemoveAtSwapBack(index);
                    groups.RemoveAtSwapBack(index);
                    matrices.RemoveAtSwapBack(index);
                    ++killCount.Value;
                }
            }
        }

        // 플레이어 방향 이동 + 주변 Enemy와 겹치지 않도록 밀어내기
        [BurstCompile]
        internal struct MoveJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> positions;
            [ReadOnly] public NativeArray<float> speeds;
            [ReadOnly] public NativeParallelMultiHashMap<int2, int> grid;
            [WriteOnly] public NativeArray<float3> nextPositions;
            [WriteOnly] public NativeArray<Matrix4x4> matrices;
            public NativeArray<float> hitTimers;
            [WriteOnly] public NativeArray<int> groups;
            public float inverseCellSize;
            public float separationRadius;
            public float3 target;
            public float stopDistance;
            public quaternion rotation;
            public float3 scale;
            public float deltaTime;

            public void Execute(int index)
            {
                var position = positions[index];

                // 높이는 Spawn 시점 값을 유지. 멈추는 거리를 지나치지 않도록 이동량 제한
                var direction = (target - position).xz;
                var distance = math.length(direction);
                var step = math.min(speeds[index] * deltaTime, distance - stopDistance);
                var move = step > 0 ? direction * (step / distance) : float2.zero;

                var separation = new SeparationVisitor
                {
                    positions = positions,
                    self = index,
                    center = position.xz,
                    radius = separationRadius,
                };

                // 셀마다 이웃 수를 따로 제한해 모든 방향의 이웃이 고르게 반영되도록 함
                var extent = new float2(separationRadius);
                var minCell = SpatialGrid.CellOf(position.xz - extent, inverseCellSize);
                var maxCell = SpatialGrid.CellOf(position.xz + extent, inverseCellSize);
                for (var x = minCell.x; x <= maxCell.x; ++x)
                {
                    for (var y = minCell.y; y <= maxCell.y; ++y)
                    {
                        separation.neighbors = 0;
                        SpatialGrid.VisitCell(grid, new int2(x, y), ref separation);
                    }
                }

                position.xz += move + separation.push * (SeparationSpeed * deltaTime);
                nextPositions[index] = position;
                matrices[index] = float4x4.TRS(position, rotation, scale);

                var hitTimer = math.max(0, hitTimers[index] - deltaTime);
                hitTimers[index] = hitTimer;
                groups[index] = hitTimer > 0 ? HitGroup : NormalGroup;
            }
        }

        // 겹친 깊이에 비례해 서로 멀어지는 방향의 합. 완전히 겹치면 길이 1
        internal struct SeparationVisitor : SpatialGrid.IVisitor
        {
            public NativeArray<float3> positions;
            public int self;
            public float2 center;
            public float radius;
            public float2 push;
            public int neighbors;   // 현재 셀에서 반영한 이웃 수

            public bool Visit(int index)
            {
                if (index == self)
                    return true;

                var offset = center - positions[index].xz;
                var sqrDistance = math.lengthsq(offset);
                if (sqrDistance >= radius * radius)
                    return true;

                // 같은 위치면 방향을 정할 수 없으므로 인덱스 순서로 좌우를 나눔
                if (sqrDistance < 1e-10f)
                {
                    push += new float2(self < index ? -1 : 1, 0);
                }
                else
                {
                    var distance = math.sqrt(sqrDistance);
                    push += offset / distance * (1 - distance / radius);
                }

                return ++neighbors < MaxSeparationNeighborsPerCell;
            }
        }

        [BurstCompile]
        internal struct ContactJob : IJob
        {
            [ReadOnly] public NativeArray<float3> positions;
            [ReadOnly] public NativeParallelMultiHashMap<int2, int> grid;
            public NativeReference<int> result;
            public float inverseCellSize;
            public float2 center;
            public float radius;

            public void Execute()
            {
                var visitor = new SpatialGrid.CountVisitor
                {
                    positions = positions,
                    center = center,
                    radius = radius,
                };

                SpatialGrid.Query(grid, inverseCellSize, center - radius, center + radius, ref visitor);
                result.Value = visitor.count;
            }
        }
    }
}
