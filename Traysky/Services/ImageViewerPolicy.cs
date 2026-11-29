namespace Traysky.Services;

public static class ImageViewerPolicy
{
    public static bool TryMove(int index, int count, bool forward, out int nextIndex)
    {
        nextIndex = index;
        if (count < 2)
            return false;

        nextIndex = forward
            ? (index + 1) % count
            : (index == 0 ? count - 1 : index - 1);
        return true;
    }
}
