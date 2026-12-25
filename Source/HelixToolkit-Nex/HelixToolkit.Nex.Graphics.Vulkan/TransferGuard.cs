namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Keeps the native objects of a resource alive while the transfer thread uses them. Destruction
/// otherwise waits only for work that was already submitted.
/// </summary>
internal sealed class TransferGuard
{
    private readonly object _lock = new();
    private readonly List<Action> _pendingReleases = [];
    private int _transfers;
    private bool _released;

    /// <summary>
    /// Holds back all releases until <see cref="End"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the resource was already released.</returns>
    public bool TryBegin()
    {
        lock (_lock)
        {
            if (_released)
            {
                return false;
            }
            ++_transfers;
            return true;
        }
    }

    public void End(VulkanContext context)
    {
        Action[] releases;
        lock (_lock)
        {
            if (--_transfers > 0 || _pendingReleases.Count == 0)
            {
                return;
            }
            releases = [.. _pendingReleases];
            _pendingReleases.Clear();
        }
        foreach (var release in releases)
        {
            context.DeferredTask(release);
        }
    }

    /// <summary>
    /// Destroys native objects once neither a transfer nor a submit uses them.
    /// </summary>
    /// <param name="immediately">Whether to skip waiting for submits.</param>
    public void Release(VulkanContext context, Action release, bool immediately = false)
    {
        lock (_lock)
        {
            _released = true;
            if (_transfers > 0)
            {
                _pendingReleases.Add(release);
                return;
            }
        }
        if (immediately)
        {
            release();
        }
        else
        {
            context.DeferredTask(release);
        }
    }
}
