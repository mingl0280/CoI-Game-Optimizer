namespace CoISimProfiler;

internal interface IResidentLane
{
    bool Owns(int entityId);
    bool CouldReceive(int receiverId,int port);
    // Unlike the game's receiver, returns the amount accepted.
    int Receive(int receiverId,int port,int productId,int offered,int productLimit,int placeholderId,int placeholderLimit);
}
