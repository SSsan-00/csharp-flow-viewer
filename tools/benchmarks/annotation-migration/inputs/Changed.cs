static class Changed
{
    static bool Review()
    {
        audit();
        return false;
    }

    static void audit() { }
}
