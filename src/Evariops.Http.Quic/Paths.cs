using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Evariops.Http.Quic;

/// <summary>Where a client is, as whoever carries the datagrams names it.</summary>
internal interface IPath
{
    bool IsSame(IPath other);

    /// <summary>Whether only the port is another, if that: the way there is the same.</summary>
    bool IsSameHost(IPath other);
}

/// <summary>
/// A way to the client. It shows that it is there by giving back what was sent there: until then, it is sent three times what came from there at the most, for whoever says that
/// he is elsewhere could have somebody else flooded so (RFC 9000, 8). In microseconds.
/// </summary>
/// <param name="name">Where it is, or null: nobody says, and there is one alone.</param>
internal sealed class ClientPath(IPath? name)
{
    private const int MostAsked = 4;            // that are remembered: the answers to those before come late, and change nothing
    private const int MostToGiveBack = 4;       // who wants more asks again
    private const int Least = 64;               // bytes of a datagram that has all of it
    private const long LeastPatience = 1_000_000; // for a way that nothing is known of; three times that, and it is given up (8.2.4)

    private readonly List<(ulong Value, bool IsWhole)> _asked = [];
    private readonly Queue<ulong> _toGiveBack = new();
    private long _askAt = long.MaxValue, _pause;
    private bool _isWide; // it carries a whole datagram

    public IPath? Name { get; } = name;

    /// <summary>Whether the client is there, for sure.</summary>
    public bool IsReachable { get; set; }

    /// <summary>The bytes that came from there, and that went there.</summary>
    public long Came { get; set; }

    public long Sent { get; set; }

    /// <summary>Those that may still go there.</summary>
    public long Room => IsReachable ? long.MaxValue : 3 * Came - Sent;

    /// <summary>Whether something is still to be known of it.</summary>
    public bool IsAsked => GivesUpAt != long.MaxValue;

    /// <summary>When it is asked no more, and is taken for one that leads nowhere.</summary>
    public long GivesUpAt { get; private set; } = long.MaxValue;

    /// <summary>When something is to be sent there next, or it is given up.</summary>
    public long LookAt => Math.Min(GivesUpAt, Room >= Least ? _askAt : long.MaxValue);

    /// <summary>Whether something is to be sent there, beside what the connection has to say, and may be.</summary>
    public bool HasToSay(long now) => (_toGiveBack.Count > 0 || _askAt <= now) && Room >= Least;

    /// <summary>Has it asked, from now on.</summary>
    /// <param name="now">The time.</param>
    /// <param name="patience">How long an answer may take, as far as is known.</param>
    public void Ask(long now, long patience) => (_askAt, GivesUpAt, _pause, _isWide) = (now, now + 3 * Math.Max(patience, LeastPatience), patience, false);

    public void Rest() => (_askAt, GivesUpAt) = (long.MaxValue, long.MaxValue);

    /// <summary>The client wants that back, by the same way.</summary>
    public void GiveBack(ulong value)
    {
        if (_toGiveBack.Count < MostToGiveBack)
            _toGiveBack.Enqueue(value);
    }

    /// <summary>What goes there: what the client wants back, and what it is to give back itself, which nobody can guess who is not there.</summary>
    /// <param name="writer">The packet.</param>
    /// <param name="isWhole">Whether it goes in a whole datagram.</param>
    /// <param name="now">The time.</param>
    public void Write(ref FrameWriter writer, bool isWhole, long now)
    {
        while (_toGiveBack.Count > 0 && writer.Left > FrameWriter.MostOf(1))
        {
            writer.Byte(FrameType.PathResponse);
            writer.Raw(_toGiveBack.Dequeue()); // and never again: who asked asks again
        }

        if (_askAt > now || writer.Left <= FrameWriter.MostOf(1))
            return;
        if (_asked.Count == MostAsked)
            _asked.RemoveAt(0);
        ulong value = 0;
        RandomNumberGenerator.Fill(MemoryMarshal.AsBytes(new Span<ulong>(ref value)));
        _asked.Add((value, isWhole));
        writer.Byte(FrameType.PathChallenge);
        writer.Raw(value);
        (_askAt, _pause) = (now + _pause, 2 * _pause);
    }

    /// <summary>The client gives something back, wherever it does so from. Gives whether that had gone there: then it is there.</summary>
    public bool Answer(ulong value, long now)
    {
        int at = _asked.FindIndex(a => a.Value == value);
        if (at < 0)
            return false;
        IsReachable = true;
        _isWide |= _asked[at].IsWhole;
        if (_isWide)
            Rest();
        else
            _askAt = now; // by a whole datagram, now that one may go there: it is to be known that they get there (8.2.1)
        return true;
    }
}

/// <summary>
/// Where the client of a connection is, and where it was (RFC 9000, 9). It is told that it may not go elsewhere of its own will, but it does not always know: the router before
/// it may give it another port at any time. The connection goes on from where the last packets come, and back to where the client was if it is not there after all: whoever is on
/// the way may have sent one of its packets from elsewhere.
/// </summary>
internal sealed class Paths
{
    private ClientPath? _before; // where it was for sure
    private ClientPath? _aside;  // where it has only asked something from
    private ClientPath _measured;

    public Paths(IPath? first) => Here = _measured = new ClientPath(first);

    public ClientPath Here { get; private set; }

    /// <summary>Whether what is known of a path is known of this one: the client has not gone elsewhere, or it is sure that it has, and <see cref="HasMoved"/> was told.</summary>
    public bool IsMeasured => Here == _measured;

    /// <summary>Whether anything was asked of the client since the connection began.</summary>
    public bool HasAsked { get; private set; }

    /// <summary>When <see cref="Look"/> has something to do, or something is to be sent, if nothing comes until then.</summary>
    public long LookAt => Math.Min(Here.LookAt, _before?.LookAt ?? long.MaxValue);

    /// <summary>The path of that name: one of those that are known, or another.</summary>
    public ClientPath Of(IPath? name)
    {
        if (name is null || Here.Name is null || name.IsSame(Here.Name))
            return Here;
        if (_before is not null && name.IsSame(_before.Name!))
            return _before;
        return _aside is not null && name.IsSame(_aside.Name!) ? _aside : new ClientPath(name);
    }

    /// <summary>The client wants something back that it has sent from there.</summary>
    public void GiveBack(ClientPath path, ulong value)
    {
        path.GiveBack(value);
        if (path != Here && path != _before)
            _aside = path;
    }

    /// <summary>The client goes on from there. It is to show that it is, and so is whoever is where it was: if that is the client, what came from here was not its doing (9.3.3).</summary>
    public void Follow(ClientPath path, long now, long patience)
    {
        ClientPath left = Here;
        Here = path;
        if (path == _aside)
            _aside = null;
        if (left.IsReachable)
        {
            _before = left;
            left.Ask(now, patience);
        }
        else if (path == _before)
        {
            _before = null;
        }

        if (!path.IsReachable)
            path.Ask(now, patience);
        HasAsked = true;
    }

    /// <summary>The client gives something back. Gives whether it was asked to, as far as is remembered.</summary>
    public bool Answer(ulong value, long now) => Here.Answer(value, now) || (_before?.Answer(value, now) ?? false);

    /// <summary>
    /// Whether the client is elsewhere than where it was measured how much the path carries, and how fast. That is said once, when it is sure.
    /// </summary>
    /// <param name="isElsewhere">Whether more than its port is another: then that says nothing of the way there (9.4).</param>
    public bool HasMoved(out bool isElsewhere)
    {
        isElsewhere = false;
        if (Here == _measured || !Here.IsReachable)
            return false;
        isElsewhere = !Here.Name!.IsSameHost(_measured.Name!);
        _measured = Here;
        return true;
    }

    /// <summary>Goes back to where the client was, if it has not shown in time that it is here.</summary>
    public void Look(long now)
    {
        if (_before is not null && now >= _before.GivesUpAt)
            _before.Rest();
        if (now >= Here.GivesUpAt)
        {
            Here.Rest();
            if (_before is not null)
                (Here, _before) = (_before, null);
        }

        if (_before is { IsAsked: false } && !Here.IsAsked)
            _before = null;
    }

    /// <summary>Where something is to be sent beside what the connection has to say, or null.</summary>
    public ClientPath? Next(long now)
    {
        if (Here.HasToSay(now))
            return Here;
        if (_before is not null && _before.HasToSay(now))
            return _before;
        ClientPath? aside = _aside;
        _aside = null; // it is written to once
        return aside?.HasToSay(now) == true ? aside : null;
    }
}
