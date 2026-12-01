static class Changed
{
    static bool Review()
    {
        var ignored = 101;
        audit();
        return false;
    }

    static void audit() { }
}
