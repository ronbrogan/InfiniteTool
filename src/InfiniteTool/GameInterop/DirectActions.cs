using InfiniteTool.GameInterop.Internal;
using Microsoft.Extensions.Logging;
using Superintendent.Core.Remote;
using System;
using System.Threading.Tasks;

namespace InfiniteTool.GameInterop
{
    /// <summary>
    /// A single data-driven memory write that makes up part of a direct action.
    /// <see cref="Offset"/> is relative to the game module's base address.
    /// </summary>
    public class DirectWrite
    {
        public nint Offset { get; set; }
        public string Op { get; set; } = "or";
        public nint Value { get; set; }
        public int Size { get; set; } = 1;
    }

    /// <summary>
    /// Runs "direct actions" - sequences of plain memory writes (defined in Data/DirectActions.json,
    /// keyed by game version) applied straight to engine request flags that the game polls.
    ///
    /// Unlike the rest of the tool this never injects mombasa or calls game code: it opens the
    /// process, writes the flags, and closes it. That keeps it usable on builds the injected
    /// feature set doesn't support, and it finds the game itself so it doesn't depend on the
    /// main attach having happened.
    /// </summary>
    public class DirectActionRunner
    {
        private readonly IDirectActionProvider provider;
        private readonly ILogger<DirectActionRunner> logger;

        public DirectActionRunner(IDirectActionProvider provider, ILogger<DirectActionRunner> logger)
        {
            this.provider = provider;
            this.logger = logger;
        }

        public Task Run(string actionId) => Task.Run(() => RunCore(actionId));

        private void RunCore(string actionId)
        {
            var target = HaloProcesses.FindAttachable();
            if (target == null)
            {
                logger.LogInformation("Direct action '{action}' skipped: no attachable Halo process", actionId);
                return;
            }

            string? version;
            try
            {
                version = target.Process.MainModule?.FileVersionInfo.FileVersion;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Direct action '{action}': couldn't read game version", actionId);
                return;
            }

            var writes = provider.GetActions(version);
            if (!writes.TryGetValue(actionId, out var steps) || steps.Length == 0)
            {
                logger.LogWarning("Direct action '{action}' has no definition for version {version}", actionId, version);
                return;
            }

            try
            {
                using var remote = new PinvokeRemoteProcess(target.Process.Id);
                foreach (var step in steps)
                {
                    ApplyWrite(remote, step);
                }
                logger.LogInformation("Direct action '{action}' applied {count} write(s) on version {version}", actionId, steps.Length, version);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Direct action '{action}' failed", actionId);
            }
        }

        private static void ApplyWrite(PinvokeRemoteProcess remote, DirectWrite step)
        {
            if (step.Size < 1 || step.Size > 8)
                throw new ArgumentOutOfRangeException(nameof(step.Size), step.Size, "Direct write size must be 1-8 bytes");

            var address = remote.GetAbsoluteAddress(step.Offset);

            Span<byte> buffer = stackalloc byte[8];
            var bytes = buffer.Slice(0, step.Size);
            remote.ReadSpanAt<byte>(address, bytes);

            ulong current = 0;
            for (var i = 0; i < step.Size; i++)
                current |= (ulong)bytes[i] << (8 * i);

            var operand = unchecked((ulong)(long)step.Value);
            var next = step.Op.ToLowerInvariant() switch
            {
                "or" => current | operand,
                "and" => current & operand,
                "set" => operand,
                _ => throw new NotSupportedException($"Unknown direct write op '{step.Op}'"),
            };

            for (var i = 0; i < step.Size; i++)
                bytes[i] = (byte)(next >> (8 * i));
            remote.WriteSpanAt<byte>(address, bytes);
        }
    }
}
