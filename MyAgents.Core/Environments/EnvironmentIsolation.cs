namespace MyAgents.Core.Environments;

/// <summary>
/// How strongly an execution environment separates the commands it runs from the host (RFC 0020 §5.1). Higher values
/// are stronger. An application sets the minimum it accepts for commands; the default is
/// <see cref="Container"/> (RFC 0020 §5.6).
/// </summary>
public enum EnvironmentIsolation
{
    /// <summary>Commands run as the host process's user, on the host.</summary>
    None = 0,

    /// <summary>Commands run as host processes under OS-level confinement.</summary>
    Process = 1,

    /// <summary>Commands run in a container that shares the host kernel.</summary>
    Container = 2,

    /// <summary>Commands run in a virtual machine with its own kernel.</summary>
    VirtualMachine = 3,
}
