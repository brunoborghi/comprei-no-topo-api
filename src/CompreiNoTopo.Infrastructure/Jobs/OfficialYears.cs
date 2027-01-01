namespace CompreiNoTopo.Infrastructure.Jobs;

/// Which years the official collection reads, and for how long the file of a new year may not exist yet.
internal static class OfficialYears
{
    /// The reports of December arrive in January, and corrections after that, in the file of the year before.
    public static List<int> Default(DateOnly today) => today.Month <= 3 ? [today.Year - 1, today.Year] : [today.Year];

    /// The quotes of the year before are complete after the last session, and that file is large.
    public static bool ReadsCotahist(int year, DateOnly today) => year == today.Year || today.Month == 1;

    /// B3 publishes the file after the first session of the year.
    public static bool CotahistMayBeMissing(int year, DateOnly today) => year == today.Year && today < new DateOnly(year, 1, 10);

    /// The file of CVM begins with the reports of January, due in February.
    public static bool CvmMayBeMissing(int year, DateOnly today) => year == today.Year && today.Month <= 2;
}
