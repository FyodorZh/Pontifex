namespace Pontifex.Raw.Reliable
{
    public interface IRawReliableClientTransport : IRawReliableTransport
    {
        /// <summary>
        /// Initializes the client transport with the user-provided handler.
        /// </summary>
        /// <param name="handler">The handler that processes transport events.</param>
        /// <returns>True if initialization was successful.</returns>
        bool Init(IRawReliableClientHandler handler);
    }
}