static class ReviewFile
{
    static void A()
    {
        KeepA();
    }

    static bool B()
    {
        MarkB();
        GrayB();
        return false;
    }

    static void KeepA() { }
    static void MarkB() { }
    static void GrayB() { }
}
