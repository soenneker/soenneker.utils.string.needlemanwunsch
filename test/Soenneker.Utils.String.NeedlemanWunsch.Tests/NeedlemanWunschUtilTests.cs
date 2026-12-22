using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;


namespace Soenneker.Utils.String.NeedlemanWunsch.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class NeedlemanWunschUtilTests : HostedUnitTest
{
    public NeedlemanWunschUtilTests(Host host) : base(host)
    {
    }

    [Test]
    public void Substitutions_ignore_unchanged_characters_and_handle_mask_collisions()
    {
        string shared = new string('a', 1000) + "xy";
        string left = "ab" + shared + "ba";
        string right = "xy" + shared + "yx";
        NeedlemanWunschStringUtil.CalculateSimilarity(left, right).Should().Be(4);
        NeedlemanWunschStringUtil.CalculateSimilarity(right, left).Should().Be(4);
        NeedlemanWunschStringUtil.CalculateSimilarity("a" + shared + "b", "\u00e1" + shared + "\u00e2").Should().Be(2);

        string shifted = "b" + shared + "a";
        NeedlemanWunschStringUtil.CalculateSimilarity("a" + shifted, shifted + "a").Should().Be(2);
    }

    [Test]
    [Arguments(63)]
    [Arguments(64)]
    [Arguments(65)]
    [Arguments(127)]
    [Arguments(128)]
    [Arguments(129)]
    public void Mixed_substitutions_cross_the_search_limit(int count)
    {
        char[] original = new string('x', 4096).ToCharArray();
        char[] edited = (char[])original.Clone();
        for (int i = 0; i < count; i++)
        {
            int index = i * (original.Length - 1) / (count - 1);
            original[index] = i % 2 == 0 ? 'a' : 'b';
            edited[index] = i % 2 == 0 ? 'b' : 'a';
        }

        // Periodic inputs may admit a cheaper shift than replacing every differing character.
        string first = new string(original);
        string second = new string(edited);
        NeedlemanWunschStringUtil.CalculateSimilarity(first, second).Should().Be(ReferenceDistance(first, second));
    }

    [Test]
    public void Unequal_repeated_inputs_count_only_available_matches()
    {
        string uniform = new string('a', 300);
        string longer = "b" + new string('a', 350) + "c";
        NeedlemanWunschStringUtil.CalculateSimilarity(uniform, longer).Should().Be(52);
        NeedlemanWunschStringUtil.CalculateSimilarity(longer, uniform).Should().Be(52);
        string mixed = "b" + new string('a', 120) + new string('d', 240);
        NeedlemanWunschStringUtil.CalculateSimilarity(new string('a', 400), mixed).Should().Be(280);
        NeedlemanWunschStringUtil.CalculateSimilarity(uniform, mixed).Should().Be(241);
        NeedlemanWunschStringUtil.CalculateSimilarity(mixed, uniform).Should().Be(241);
    }

    [Test]
    [Arguments(2)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(9)]
    [Arguments(16)]
    [Arguments(17)]
    [Arguments(64)]
    [Arguments(65)]
    public void Widely_separated_substitutions_return_exact_distance(int edits)
    {
        string text = new string('a', edits > 17 ? 2049 : 513);
        char[] changed = text.ToCharArray();
        for (int i = 0; i < edits; i++)
            changed[i * (text.Length - 1) / (edits - 1)] = '\u03bb';

        NeedlemanWunschStringUtil.CalculateSimilarity(text, new string(changed)).Should().Be(edits);
    }

    [Test]
    public void Long_shifted_runs_allow_gaps_in_both_directions()
    {
        string run = new string('a', 256) + new string('b', 256);
        NeedlemanWunschStringUtil.CalculateSimilarity("x" + run, run + "y").Should().Be(2);
        NeedlemanWunschStringUtil.CalculateSimilarity(run + "yz", "x" + run).Should().Be(3);
        NeedlemanWunschStringUtil.CalculateSimilarity("x" + run, run + "yz").Should().Be(3);
    }

    [Test]
    [Arguments(129)]
    [Arguments(513)]
    public void Interleaved_characters_and_a_missing_symbol_match_expected_scores(int length)
    {
        string pattern = new string('a', length / 2) + "\ud800" + new string('b', length - length / 2 - 1);
        string text = "!" + string.Join("!", pattern.ToCharArray()) + "!";
        string missing = text.Replace('\ud800', '?');

        NeedlemanWunschStringUtil.CalculateSimilarity(text, pattern).Should().Be(text.Length - length);
        NeedlemanWunschStringUtil.CalculateSimilarity(pattern, text).Should().Be(text.Length - length);
        NeedlemanWunschStringUtil.CalculateSimilarity(missing, pattern).Should().Be(text.Length - length + 1);
        NeedlemanWunschStringUtil.CalculateSimilarity(pattern, missing).Should().Be(text.Length - length + 1);
    }

    [Test]
    [Arguments(17)]
    [Arguments(24)]
    [Arguments(32)]
    [Arguments(33)]
    [Arguments(48)]
    [Arguments(64)]
    [Arguments(65)]
    [Arguments(127)]
    [Arguments(128)]
    [Arguments(129)]
    [Arguments(513)]
    public void Mixed_alphabets_match_the_reference_row(int length)
    {
        // The last five symbols share a lookup slot. Include NUL and unpaired UTF-16 code units.
        foreach (string alphabet in new[] { "abcd", "a\0\u00e9\u03a9\ud800", "\0\u0081\u0102\u0183\u0204" })
        {
            var random = new System.Random(length);
            string Make() => string.Create(length, alphabet, (result, chars) =>
            {
                for (int i = 0; i < result.Length; i++)
                    result[i] = chars[random.Next(chars.Length)];
            });

            string first = "!" + Make() + "?";
            string second = Make();
            NeedlemanWunschStringUtil.CalculateSimilarity(first, second).Should().Be(ReferenceDistance(first, second));
        }
    }

    [Test]
    [Arguments(3)]
    [Arguments(8)]
    [Arguments(16)]
    [Arguments(17)]
    [Arguments(63)]
    [Arguments(64)]
    [Arguments(65)]
    [Arguments(1027)]
    public void Unicode_and_null_characters_do_not_match_block_padding(int length)
    {
        string first = "λ" + new string('界', length - 2) + "\0";
        string second = "\0" + new string('界', length - 2) + "λ";
        NeedlemanWunschStringUtil.CalculateSimilarity(first, second).Should().Be(2);
    }

    [Test]
    [Arguments(63)]
    [Arguments(64)]
    [Arguments(65)]
    [Arguments(128)]
    [Arguments(129)]
    [Arguments(1024)]
    [Arguments(1025)]
    public void Distance_counts_edits_across_word_boundaries(int length)
    {
        string middle = new string('a', length - 2);
        string first = "x" + middle + "y";
        string second = "λ" + middle.Insert(middle.Length / 2, "!") + "z";

        NeedlemanWunschStringUtil.CalculateSimilarity(first, second).Should().Be(3);
        NeedlemanWunschStringUtil.CalculateSimilarity(second, first).Should().Be(3);
    }

    [Test]
    [Arguments("", "", 0)]
    [Arguments("abc", "", 3)]
    [Arguments("", "xyz", 3)]
    [Arguments("kitten", "sitting", 3)]
    [Arguments("kitten", "kitten", 0)]
    [Arguments("abc", "def", 3)]
    [Arguments("abcdef", "abc", 3)]
    [Arguments("abc", "abcd", 1)]
    public void CalculateSimilarity_Returns_Correct_Similarity_Score(string str1, string str2, int expectedScore)
    {
        int similarityScore = NeedlemanWunschStringUtil.CalculateSimilarity(str1, str2);

        similarityScore.Should().Be(expectedScore);
    }


    [Test]
    [Arguments("", "", 100.0)]
    [Arguments("abc", "", 0.0)]
    [Arguments("", "xyz", 0.0)]
    [Arguments("kitten", "sitting", 57.1428)]
    [Arguments("kitten", "kitten", 100.0)]
    [Arguments("abc", "def", 0.0)]
    [Arguments("abcdef", "abc", 50.0)]
    [Arguments("abc", "abcd", 75.0)]
    public void CalculateSimilarityPercentage_Returns_Correct_Percentage(string str1, string str2, double expectedPercentage)
    {
        double similarityPercentage = NeedlemanWunschStringUtil.CalculateSimilarityPercentage(str1, str2);

        similarityPercentage.Should().BeApproximately(expectedPercentage, 0.001);
    }

    private static int ReferenceDistance(string first, string second)
    {
        int length = second.Length;
        var row = new int[length + 1];
        for (int j = 1; j <= length; j++)
            row[j] = j;

        foreach (char c in first)
        {
            int diagonal = row[0];
            row[0]++;
            for (int j = 1; j <= length; j++)
            {
                int above = row[j];
                row[j] = c == second[j - 1] ? diagonal : 1 + System.Math.Min(diagonal, System.Math.Min(above, row[j - 1]));
                diagonal = above;
            }
        }

        return row[^1];
    }
}
