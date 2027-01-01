namespace System.Runtime.CompilerServices;

/// <summary>
/// Has the runtime suspend an async method, as .NET 11 can, and not a state machine that the compiler makes of it. The compiler knows this attribute by its name.
/// </summary>
/// <remarks>
/// It is for methods that nearly always end without a wait, one within the other: there is nothing to be set up for those. They are the ones that read the head of a request of HTTP/3, which cost 3 to 5 % less processor for a
/// short request so. A method that does wait costs more, for the runtime makes an object of each wait and uses none again: <see cref="PoolingAsyncValueTaskMethodBuilder"/> is not asked then. With all of the server so, a request
/// of HTTP/1.1 took 14 % more instructions; with the method that awaits the handler, one whose handler waits allocated 12 % more.
/// </remarks>
/// <param name="isOn"><see cref="Since11"/>, for .NET 10 has it as a preview alone.</param>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RuntimeAsyncMethodGenerationAttribute(bool isOn) : Attribute
{
#if NET11_0_OR_GREATER
    public const bool Since11 = true;
#else
    public const bool Since11 = false;
#endif

    public bool IsOn { get; } = isOn;
}
