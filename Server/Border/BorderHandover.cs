using System.Numerics;
using Common.Ecs;
using Common.Networking.Rpc;
using Common.Physics;
using Common.SpacialPartitioning;
using Interception;
using Server.Common.Core;
using Server.Common.Rpc;

namespace Server.Border;

/// <summary>The other workers and the players, as <see cref="BorderHandover"/> sees them.</summary>
public interface IBorderPeers
{
    /// <summary>The worker whose region has the chunk, or <see cref="ServerId.Invalid"/>.</summary>
    ServerId OwnerOf(ChunkCoord chunk);

    /// <summary>Whether the worker is still part of the cluster, connected or not.</summary>
    bool Exists(ServerId server);

    /// <summary>To call it, or null while there is no connection.</summary>
    IBorder? LinkTo(ServerId server);

    /// <summary>Tells the players that may see them, before this tick's chunks go out.</summary>
    void Transferred(u64 tick, IReadOnlyList<Transfer> transfers);
}

/// <summary>An entity that changed servers.</summary>
/// <param name="Chunk">Where this server has or had it.</param>
public readonly record struct Transfer(ChunkCoord Chunk, NetEntId From, NetEntId To);

/// <summary>
/// Hands entities that left this worker's region (<see cref="NServerEcs.Strays"/>) to the worker they are in now, and
/// takes the ones others offer; see <see cref="IBorder"/> for the protocol. Without the network, so tests can run
/// several in one process.
/// </summary>
/// <remarks>
/// <para>Everything runs in the tick under the world lock.</para>
/// <para>A stray stays visible and simulated here for as long as nobody takes it: while it is refused, while the
/// neighbour is down, or beyond the edge of the world.</para>
/// <para>Bodies don't collide across a border yet (P10), so where a trial body meets something the old owner doesn't
/// have, the two disagree. After <see cref="MaxDisagreements"/> of those the old owner insists: the receiver's side of
/// the border is where the obstacles are. The body may then be pushed out of something.</para>
/// <para>Not covered: an entity deleted here between a resting offer and its answer lives on over there.</para>
/// </remarks>
[ExcludeFromInterception]
public sealed class BorderHandover(NServerEcs world, ServerId me, IBorderPeers peers, Func<Destructibles?> destructibles,
    ServerMetrics metrics, ILogger logger)
{
    /// <summary>Entities per call; about 150 bytes each, and a pile that slides over a border comes at once.</summary>
    private const i32 MaxBatch = 512;

    /// <summary>Ticks from an offer to its check: one or two on the way, and at least one for the trial body to move.</summary>
    private const u64 MinCheckAfter = 3;
    private const u64 MaxCheckAfter = 16;

    /// <summary>Poses a trial body keeps for comparing. More than a check is ever behind.</summary>
    private const i32 History = 32;

    /// <summary>Ticks until an offer without an answer is sent again, and until a trial without a check ends.</summary>
    public const u64 AnswerTimeout = 50;

    /// <summary>Ticks before an entity just taken is offered to anyone, so one on the line doesn't go to and fro.</summary>
    private const u64 Settle = 50;

    /// <summary>Ticks from a refusal to the next offer; doubled each time.</summary>
    private const u64 RetryAfter = 5;

    public const i32 MaxDisagreements = 2;

    /// <summary>Ticks a taken entity's old name is remembered, to answer an offer that is repeated.</summary>
    private const u64 TakenMemory = 3000;

    private const f32 PositionTolerance = 0.05f;
    private const f32 AngleTolerance = 2 * MathF.PI / 180;

    private sealed class Offered
    {
        public ServerId To;

        /// <summary>When it was offered; an answer is due. Null while it isn't on offer.</summary>
        public u64? At;

        public u64 CheckAt;
        public bool Checked;
        public i32 Disagreements;
        public u64 NotBefore;
    }

    private sealed class Trial
    {
        public required EntityId Entity;
        public required u64 Since;
        public readonly HandoverPose[] Poses = new HandoverPose[History];
    }

    private readonly List<BorderMessage> _inbox = [];
    private readonly Dictionary<EntityId, Offered> _offers = [];
    private readonly Dictionary<NetEntId, Trial> _trials = [];
    private readonly Dictionary<NetEntId, (EntityId Entity, u64 At)> _taken = [];

    /// <summary>Entities taken a moment ago, by when they may be offered.</summary>
    private readonly Dictionary<EntityId, u64> _settling = [];

    private readonly Dictionary<ServerId, u64> _checkAfter = [];
    private readonly Dictionary<ServerId, (List<EntityId> Entities, List<EntityId> NewIds)> _took = [];
    private readonly Dictionary<ServerId, (List<EntityId> Entities, List<HandoverRefusal> Reasons)> _refused = [];
    private readonly List<Transfer> _transfers = [];
    private readonly List<EntityId> _done = [];
    private u64 _tick;
    private f32 _deltaTime;

    /// <summary>Totals since the start; all but Given count what others offered.</summary>
    public HandoverCounts Counts { get; private set; }

    /// <summary>Entities offered whose answer is due, and trial bodies.</summary>
    public (i32 Offers, i32 Trials) Pending => (_offers.Values.Count(offer => offer.At is not null), _trials.Count);

    internal void Receive(BorderMessage message) => _inbox.Add(message);

    /// <param name="tick">The tick that starts; nothing has moved in it yet.</param>
    public void Tick(u64 tick, f32 deltaTime)
    {
        (_tick, _deltaTime) = (tick, deltaTime);
        foreach (var trial in _trials.Values) trial.Poses[tick % History] = PoseOf(trial.Entity);

        var early = 0;
        for (var i = 0; i < _inbox.Count; i++)
        {
            switch (_inbox[i])
            {
                // Its sender's ticks are slightly ahead of ours.
                case CheckMessage check when check.Tick > tick && check.Tick - tick <= AnswerTimeout:
                    _inbox[early++] = check;
                    break;
                case OfferMessage offer: OnOffer(offer); break;
                case CheckMessage check: OnCheck(check); break;
                case TookMessage took: OnTook(took); break;
                case RefusedMessage refused: OnRefused(refused); break;
            }
        }

        _inbox.RemoveRange(early, _inbox.Count - early);
        ExpireTrials();
        Answer();
        SendChecks();
        OfferStrays();
        Forget();

        if (_transfers.Count == 0) return;
        peers.Transferred(tick, _transfers);
        _transfers.Clear();
    }

    // The old owner's side.

    private void OfferStrays()
    {
        if (world.Strays.Count == 0) return;
        Dictionary<(ServerId To, bool Insist), List<EntityId>>? batches = null;
        foreach (var entity in world.Strays)
        {
            _offers.TryGetValue(entity, out var offer);
            if (offer?.At is not null) continue; // its answer decides

            // A structure is static and stays with the worker that built it.
            if (!world.IsAlive(entity) || world.Store<Destructible>().Has(entity) || !IsOutside(entity, out var chunk))
            {
                _done.Add(entity);
                continue;
            }

            if (offer is not null && _tick < offer.NotBefore) continue;
            if (_settling.TryGetValue(entity, out var settled) && _tick < settled) continue;
            var to = peers.OwnerOf(chunk);
            if (to == ServerId.Invalid || to == me || peers.LinkTo(to) is null) continue;
            var key = (to, offer is { Disagreements: >= MaxDisagreements });
            batches ??= [];
            if (!batches.TryGetValue(key, out var batch)) batches[key] = batch = [];
            batch.Add(entity);
        }

        foreach (var entity in _done)
        {
            world.Strays.Remove(entity);
            _offers.Remove(entity);
        }

        _done.Clear();
        if (batches is null) return;
        foreach (var ((to, insist), entities) in batches)
        foreach (var batch in entities.Chunk(MaxBatch))
            SendOffer(to, insist, batch);
    }

    private void SendOffer(ServerId to, bool insist, EntityId[] entities)
    {
        var components = new List<u8>();
        EntityColumns.Write(components, world, entities, ComponentSync.Workers);
        var pieces = destructibles() is { } known && entities.Any(world.Store<LoosePart>().Has)
            ? StructureCodec.WriteGroups([.. entities.Select(entity => known.PiecesOf(entity) ?? [])])
            : [];
        if (!Send(to, border => border.Offer(_tick, insist, entities, components.ToArray(), pieces))) return;
        foreach (var entity in entities)
        {
            if (!_offers.TryGetValue(entity, out var offer)) _offers[entity] = offer = new Offered();
            (offer.To, offer.At, offer.Checked) = (to, _tick, false);
            offer.CheckAt = _tick + _checkAfter.GetValueOrDefault(to, MinCheckAfter);
        }
    }

    /// <summary>Sends the poses that are due, and offers again what got no answer.</summary>
    private void SendChecks()
    {
        Dictionary<ServerId, List<EntityId>>? checks = null;
        Dictionary<ServerId, List<EntityId>>? again = null;
        foreach (var (entity, offer) in _offers)
        {
            if (offer.At is not { } at) continue;
            if (!world.IsAlive(entity)) _done.Add(entity); // no check comes, so the trial over there ends
            else if (_tick - at > AnswerTimeout)
            {
                // It may have been taken, so only the same worker may get it, unless that one is gone.
                if (peers.Exists(offer.To)) Add(ref again, offer.To, entity);
                else _done.Add(entity);
            }
            else if (!offer.Checked && _tick >= offer.CheckAt)
            {
                offer.Checked = true;
                Add(ref checks, offer.To, entity);
            }
        }

        foreach (var entity in _done) _offers.Remove(entity);
        _done.Clear();

        foreach (var (to, entities) in checks ?? [])
        foreach (var batch in entities.Chunk(MaxBatch))
        {
            HandoverPose[] poses = [.. batch.Select(PoseOf)];
            Send(to, border => border.Check(_tick, batch, poses));
        }

        foreach (var (to, entities) in again ?? [])
        foreach (var batch in entities.Chunk(MaxBatch))
            SendOffer(to, false, batch);

        static void Add(ref Dictionary<ServerId, List<EntityId>>? lists, ServerId to, EntityId entity)
        {
            lists ??= [];
            if (!lists.TryGetValue(to, out var list)) lists[to] = list = [];
            list.Add(entity);
        }
    }

    private void OnTook(TookMessage message)
    {
        var given = 0;
        for (var i = 0; i < Math.Min(message.Entities.Length, message.NewIds.Length); i++)
        {
            var entity = message.Entities[i];
            _offers.Remove(entity);
            _settling.Remove(entity);
            world.Strays.Remove(entity);
            if (!world.IsAlive(entity)) continue; // the answer to an offer sent twice
            _transfers.Add(new Transfer(world.Spacial.Get(entity).CurrentChunk, new NetEntId(me, entity),
                new NetEntId(message.From, message.NewIds[i])));
            world.DeleteEntity(entity);
            given++;
        }

        Counts = Counts with { Given = Counts.Given + given };
        logger.LogDebug("{Server} took {Count} entities", message.From, given);
    }

    private void OnRefused(RefusedMessage message)
    {
        var late = false;
        for (var i = 0; i < Math.Min(message.Entities.Length, message.Reasons.Length); i++)
        {
            if (!_offers.TryGetValue(message.Entities[i], out var offer) || offer.To != message.From) continue;
            offer.At = null;
            switch (message.Reasons[i])
            {
                case HandoverRefusal.Late:
                    late = true;
                    offer.NotBefore = _tick;
                    break;
                case HandoverRefusal.Disagreed:
                    offer.NotBefore = _tick + (RetryAfter << Math.Min(offer.Disagreements++, 5));
                    break;
                default:
                    offer.NotBefore = _tick + RetryAfter;
                    break;
            }

            world.Strays.Add(message.Entities[i]); // looked at again, also if it came back meanwhile
        }

        if (!late) return;
        var after = Math.Min(_checkAfter.GetValueOrDefault(message.From, MinCheckAfter) + 2, MaxCheckAfter);
        _checkAfter[message.From] = after;
        logger.LogInformation("Offers reach {Server} late; checking them after {Ticks} ticks from now on", message.From, after);
    }

    // The new owner's side.

    private void OnOffer(OfferMessage offer)
    {
        var members = new EntityId[offer.Entities.Length];
        for (var i = 0; i < members.Length; i++)
        {
            var name = new NetEntId(offer.From, offer.Entities[i]);
            if (_taken.TryGetValue(name, out var taken))
            {
                Took(name, taken.Entity);
                continue;
            }

            if (_trials.Remove(name, out var old)) world.DeleteEntity(old.Entity);
            members[i] = world.CreateEntity();
        }

        List<ConvexHull[]> pieces = [];
        try
        {
            EntityColumns.Read(offer.Components, world, members, ComponentSync.Workers);
            if (offer.Pieces.Length > 0) pieces = StructureCodec.ReadGroups(offer.Pieces);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            // Another build. The sender keeps them.
            logger.LogError(e, "Could not read {Count} entities that {Server} offers", members.Length, offer.From);
            foreach (var entity in members)
                if (world.IsAlive(entity)) world.DeleteEntity(entity);
            return;
        }

        for (var i = 0; i < members.Length; i++)
        {
            var entity = members[i];
            if (!world.IsAlive(entity)) continue;
            var name = new NetEntId(offer.From, offer.Entities[i]);
            if (!world.Position.Has(entity) || IsOutside(entity, out _))
            {
                Refuse(name, entity, HandoverRefusal.Elsewhere);
                continue;
            }

            if (i < pieces.Count && pieces[i].Length > 0) destructibles()?.Adopt(entity, pieces[i]);
            // Nothing to compare for what doesn't move by itself, and a resting body isn't woken.
            var moves = world.RigidBody.TryGet(entity, out var body) && body.Type == BodyType.Dynamic &&
                        !(world.Velocity.TryGet(entity, out var velocity) && velocity.Resting);
            if (moves) MoveOn(entity, ((f32)_tick - offer.Tick) * _deltaTime);
            if (offer.Insist || !moves)
            {
                if (offer.Insist) Counts = Counts with { Insisted = Counts.Insisted + 1 };
                Take(name, entity);
                continue;
            }

            var trial = _trials[name] = new Trial { Entity = entity, Since = _tick };
            trial.Poses[_tick % History] = PoseOf(entity);
        }
    }

    private void OnCheck(CheckMessage check)
    {
        for (var i = 0; i < Math.Min(check.Entities.Length, check.Poses.Length); i++)
        {
            var name = new NetEntId(check.From, check.Entities[i]);
            if (!_trials.TryGetValue(name, out var trial)) continue; // taken already, or offered again soon
            if (check.Tick <= trial.Since || _tick - check.Tick >= History)
                Refuse(name, trial.Entity, HandoverRefusal.Late);
            else if (Agree(trial.Poses[check.Tick % History], check.Poses[i], trial.Entity))
                Take(name, trial.Entity);
            else
                Refuse(name, trial.Entity, HandoverRefusal.Disagreed);
        }
    }

    /// <summary>Close enough that nobody sees the difference; a faster body may be off by a tick's way more.</summary>
    private bool Agree(in HandoverPose mine, in HandoverPose theirs, EntityId entity)
    {
        world.Velocity.TryGet(entity, out var velocity);
        var angle = 2 * MathF.Acos(Math.Min(MathF.Abs(Quaternion.Dot(mine.Rotation, theirs.Rotation)), 1));
        return Vector3.Distance(mine.Position, theirs.Position) <=
               PositionTolerance + velocity.Linear.Length() * _deltaTime &&
               angle <= AngleTolerance + velocity.Angular.Length() * _deltaTime;
    }

    /// <summary>The offer was some ticks on the way.</summary>
    private void MoveOn(EntityId entity, f32 seconds)
    {
        if (seconds == 0 || !world.Velocity.TryGet(entity, out var velocity)) return;
        world.Position.Edit(entity).Value += velocity.Linear * seconds;
        var turn = velocity.Angular.Length() * seconds;
        if (MathF.Abs(turn) < 1e-6f || !world.Rotation.Has(entity)) return;
        ref var rotation = ref world.Rotation.Edit(entity);
        rotation.Value = Quaternion.Normalize(Quaternion.Concatenate(rotation.Value,
            Quaternion.CreateFromAxisAngle(Vector3.Normalize(velocity.Angular), turn)));
    }

    private void Take(NetEntId name, EntityId entity)
    {
        _trials.Remove(name);
        world.Place(entity);
        _taken[name] = (entity, _tick);
        _settling[entity] = _tick + Settle;
        _transfers.Add(new Transfer(world.Spacial.Get(entity).CurrentChunk, name, new NetEntId(me, entity)));
        Counts = Counts with { Taken = Counts.Taken + 1 };
        metrics.Handover("took");
        Took(name, entity);
    }

    private void Took(NetEntId name, EntityId entity)
    {
        if (!_took.TryGetValue(name.Server, out var lists)) _took[name.Server] = lists = ([], []);
        lists.Entities.Add(name.Entity);
        lists.NewIds.Add(entity);
    }

    private void Refuse(NetEntId name, EntityId entity, HandoverRefusal reason)
    {
        _trials.Remove(name);
        world.DeleteEntity(entity);
        if (!_refused.TryGetValue(name.Server, out var lists)) _refused[name.Server] = lists = ([], []);
        lists.Entities.Add(name.Entity);
        lists.Reasons.Add(reason);
        if (reason == HandoverRefusal.Disagreed) Counts = Counts with { Disagreed = Counts.Disagreed + 1 };
        if (reason == HandoverRefusal.Late) Counts = Counts with { Late = Counts.Late + 1 };
        metrics.Handover(reason switch
        {
            HandoverRefusal.Disagreed => "disagreed",
            HandoverRefusal.Late => "late",
            _ => "elsewhere",
        });
    }

    /// <summary>What can't be sent now is asked for again: the old owner offers until it gets an answer.</summary>
    private void Answer()
    {
        foreach (var (to, (entities, newIds)) in _took)
        {
            if (entities.Count == 0) continue;
            Send(to, border => border.Took(entities.ToArray(), newIds.ToArray()));
            entities.Clear();
            newIds.Clear();
        }

        foreach (var (to, (entities, reasons)) in _refused)
        {
            if (entities.Count == 0) continue;
            Send(to, border => border.Refused(entities.ToArray(), reasons.ToArray()));
            entities.Clear();
            reasons.Clear();
        }
    }

    private void ExpireTrials()
    {
        foreach (var (name, trial) in _trials)
        {
            if (_tick - trial.Since <= AnswerTimeout) continue;
            world.DeleteEntity(trial.Entity);
            _trials.Remove(name); // allowed while enumerating
        }
    }

    private void Forget()
    {
        if (_tick % 64 != 0) return;
        foreach (var (name, taken) in _taken)
            if (_tick - taken.At > TakenMemory) _taken.Remove(name);
        foreach (var (entity, until) in _settling)
            if (_tick >= until) _settling.Remove(entity);
    }

    private bool IsOutside(EntityId entity, out ChunkCoord chunk)
    {
        ref readonly var position = ref world.Position.Get(entity);
        chunk = world.Grid.GetChunkCoord(position.Value, position.Level);
        world.ChunkFor(position, out var outside);
        return outside;
    }

    private HandoverPose PoseOf(EntityId entity) => new(world.Position.Get(entity).Value,
        world.Rotation.TryGet(entity, out var rotation) ? rotation.Value : Quaternion.Identity);

    private bool Send(ServerId to, Action<IBorder> call)
    {
        if (peers.LinkTo(to) is not { } border) return false;
        try
        {
            call(border);
            return true;
        }
        catch (RpcException e)
        {
            logger.LogDebug(e, "Could not reach {Server} over the border", to);
            return false;
        }
    }
}

/// <param name="Given">Entities another worker took from this one.</param>
/// <param name="Taken">Entities this one took, <paramref name="Insisted"/> of them without a trial.</param>
/// <param name="Disagreed">Refusals because the trial went elsewhere.</param>
/// <param name="Late">Refusals because the offer came too late to compare.</param>
public readonly record struct HandoverCounts(i64 Given, i64 Taken, i64 Insisted, i64 Disagreed, i64 Late);
