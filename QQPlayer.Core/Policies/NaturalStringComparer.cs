using System.Runtime.InteropServices;

namespace QQPlayer.Core.Policies;

/// <summary>
/// Natural / logical string comparer that orders numbers numerically (e.g., "ep2" before "ep10").
/// Uses Windows Shlwapi StrCmpLogicalW where available, with a managed fallback.
/// </summary>
public sealed class NaturalStringComparer : IComparer<string?>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                return StrCmpLogicalW(x, y);
            }
            catch
            {
                // Fallback to managed compare if P/Invoke fails
            }
        }

        return CompareManaged(x, y);
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);

    private static int CompareManaged(string strA, string strB)
    {
        int lenA = strA.Length, lenB = strB.Length;
        int iA = 0, iB = 0;

        while (iA < lenA && iB < lenB)
        {
            char cA = strA[iA];
            char cB = strB[iB];

            if (char.IsDigit(cA) && char.IsDigit(cB))
            {
                int startA = iA;
                while (iA < lenA && char.IsDigit(strA[iA])) iA++;
                int startB = iB;
                while (iB < lenB && char.IsDigit(strB[iB])) iB++;

                var numStrA = strA.Substring(startA, iA - startA).TrimStart('0');
                var numStrB = strB.Substring(startB, iB - startB).TrimStart('0');

                if (numStrA.Length != numStrB.Length)
                {
                    return numStrA.Length.CompareTo(numStrB.Length);
                }

                int numCmp = string.CompareOrdinal(numStrA, numStrB);
                if (numCmp != 0) return numCmp;

                // If numerical value matches, the one with fewer leading zeros comes first
                int zeroDiff = (iA - startA) - (iB - startB);
                if (zeroDiff != 0) return zeroDiff;
            }
            else
            {
                int cmp = char.ToUpperInvariant(cA).CompareTo(char.ToUpperInvariant(cB));
                if (cmp != 0) return cmp;
                iA++;
                iB++;
            }
        }

        return (lenA - iA).CompareTo(lenB - iB);
    }
}
