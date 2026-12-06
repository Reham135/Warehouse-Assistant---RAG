using WarehouseAssistant.Infrastructure.Privacy;

namespace WarehouseAssistant.Tests;

public class RegexPiiRedactorTests
{
    private static readonly RegexPiiRedactor Redactor = new();

    // ---- what it catches ----

    [Fact]
    public void Redacts_an_email_inside_a_sentence()
    {
        var r = Redactor.Redact("Contact jane.doe+ops@example.co.uk about SOP-REC-01.");
        Assert.Equal("Contact [EMAIL_1] about SOP-REC-01.", r.Text);
        Assert.Equal(1, r.Counts["EMAIL"]);
    }

    [Fact]
    public void Same_value_gets_the_same_placeholder_and_different_values_get_new_ones()
    {
        var r = Redactor.Redact("a@x.com then b@x.com then a@x.com again");
        Assert.Equal("[EMAIL_1] then [EMAIL_2] then [EMAIL_1] again", r.Text);
        Assert.Equal(3, r.Counts["EMAIL"]);
        Assert.Equal(3, r.Total);
    }

    [Theory]
    [InlineData("call +20 100 123 4567 today")]
    [InlineData("call +44 20 7946 0958 today")]
    [InlineData("call (555) 123-4567 today")]
    [InlineData("call 555-123-4567 today")]
    [InlineData("call 01012345678 today")]
    [InlineData("call 02 2345 6789 today")]
    public void Redacts_phone_numbers_in_common_formats(string input)
    {
        var r = Redactor.Redact(input);
        Assert.Equal("call [PHONE_1] today", r.Text);
    }

    [Fact]
    public void One_number_written_two_ways_is_one_placeholder()
    {
        var r = Redactor.Redact("+20 100 123 4567 and +201001234567");
        Assert.Equal("[PHONE_1] and [PHONE_1]", r.Text);
    }

    [Theory]
    [InlineData("pay 4111 1111 1111 1111 now")]
    [InlineData("pay 4111-1111-1111-1111 now")]
    [InlineData("pay 4111111111111111 now")]
    public void Redacts_luhn_valid_card_numbers(string input) =>
        Assert.Equal("pay [CARD_1] now", Redactor.Redact(input).Text);

    [Fact]
    public void Does_not_label_a_luhn_invalid_digit_run_as_a_card()
    {
        var r = Redactor.Redact("ref 1234 5678 9012 3457 end");
        Assert.DoesNotContain("[CARD", r.Text);
    }

    [Theory]
    [InlineData("GB82 WEST 1234 5698 7654 32")]
    [InlineData("DE89 3704 0044 0532 0130 00")]
    [InlineData("GB82WEST12345698765432")]
    public void Redacts_valid_ibans(string iban) =>
        Assert.Equal("account [IBAN_1] ok", Redactor.Redact($"account {iban} ok").Text);

    [Fact]
    public void A_bad_checksum_iban_is_not_labelled_iban_but_its_digits_are_still_caught_as_a_number()
    {
        // Over-redaction by design: a mistyped IBAN is still someone's account number. The leftover "GB82 WEST" and "33"
        // show the cost, a partial redaction rather than a clean one.
        var r = Redactor.Redact("account GB82 WEST 1234 5698 7654 33 ok");
        Assert.DoesNotContain("[IBAN", r.Text);
        Assert.DoesNotContain("1234 5698 7654", r.Text);
    }

    [Fact]
    public void Redacts_a_structurally_valid_egyptian_national_id_as_national_id_not_card_or_phone()
    {
        var r = Redactor.Redact("id 29001011234567 on file");
        Assert.Equal("id [NATIONAL_ID_1] on file", r.Text);
    }

    [Fact]
    public void Rejects_a_fourteen_digit_number_with_an_impossible_month()
    {
        var r = Redactor.Redact("code 29013011234567 here");
        Assert.DoesNotContain("[NATIONAL_ID", r.Text);
    }

    [Fact]
    public void Redacts_valid_ssn_but_not_impossible_ones()
    {
        Assert.Equal("ssn [SSN_1]", Redactor.Redact("ssn 123-45-6789").Text);
        Assert.Equal("ssn 000-12-3456", Redactor.Redact("ssn 000-12-3456").Text);
        Assert.Equal("ssn 666-12-3456", Redactor.Redact("ssn 666-12-3456").Text);
        Assert.Equal("ssn 900-12-3456", Redactor.Redact("ssn 900-12-3456").Text);
    }

    [Fact]
    public void Redacts_ipv4_addresses_but_not_out_of_range_octets()
    {
        Assert.Equal("from [IP_1] to [IP_2]", Redactor.Redact("from 192.168.1.25 to 10.0.0.7").Text);
        Assert.Equal("addr 999.1.1.1", Redactor.Redact("addr 999.1.1.1").Text);
    }

    [Fact]
    public void Counts_never_contain_the_original_values_and_output_never_contains_them()
    {
        var secrets = new[] { "jane.doe@example.com", "+20 100 123 4567", "4111 1111 1111 1111", "GB82 WEST 1234 5698 7654 32", "123-45-6789", "192.168.1.25" };
        var r = Redactor.Redact(string.Join(" | ", secrets));

        foreach (var s in secrets) Assert.DoesNotContain(s, r.Text);
        Assert.Equal(6, r.Total);
        Assert.All(r.Counts.Keys, k => Assert.DoesNotContain("@", k));
    }

    [Fact]
    public void Empty_input_is_returned_unchanged_with_no_findings()
    {
        var r = Redactor.Redact("");
        Assert.Equal("", r.Text);
        Assert.Equal(0, r.Total);
    }

    // ---- what it must NOT touch: warehouse text is full of numbers ----

    [Theory]
    [InlineData("See SOP-REC-01 and SOP-DMG-02.")]
    [InlineData("Write-offs above $5,000 need Finance; up to $500 is the Shift Supervisor.")]
    [InlineData("Target accuracy is 99.5% and pick accuracy 99.8%.")]
    [InlineData("Order cut-off is 16:00; manifests close at 17:30 on 2026-10-31.")]
    [InlineData("Chilled goods must stay between 2°C and 8°C.")]
    [InlineData("Maximum pallet height is 1.8 metres and weight 1,000 kg.")]
    [InlineData("Limit of 2,000 units of aerosols; call extension 400.")]
    [InlineData("Lithium batteries are UN3480, labelled GS1-128 on ISPM-15 pallets.")]
    [InlineData("Version 4.2 applies; the window is 30 days and 48 hours.")]
    [InlineData("Dock doors R1 to R6 and D1 to D8, cage Q-1, store HZ-1.")]
    public void Leaves_ordinary_warehouse_text_untouched(string text) =>
        Assert.Equal(text, Redactor.Redact(text).Text);

    [Fact]
    public void Leaves_the_entire_sample_corpus_untouched()
    {
        var docs = Directory.GetFiles(RepoRoot.Find("data", "documents"), "*.md");
        Assert.NotEmpty(docs);
        foreach (var file in docs)
        {
            var text = File.ReadAllText(file);
            var r = Redactor.Redact(text);
            Assert.True(r.Total == 0, $"{Path.GetFileName(file)}: unexpected redactions {string.Join(", ", r.Counts)}");
        }
    }

    // ---- documented limitations, pinned so nobody mistakes this for NER ----

    [Fact]
    public void KNOWN_LIMITATION_names_and_addresses_are_not_detected()
    {
        const string text = "Driver John Smith, 14 Harbour Street, Alexandria, signed the delivery note.";
        Assert.Equal(text, Redactor.Redact(text).Text);
    }

    [Fact]
    public void KNOWN_LIMITATION_obfuscated_emails_are_not_detected()
    {
        const string text = "write to jane dot doe at example dot com";
        Assert.Equal(text, Redactor.Redact(text).Text);
    }
}

public static class RepoRoot
{
    public static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WarehouseAssistant.sln"))) dir = dir.Parent;
        return Path.Combine([dir?.FullName ?? throw new DirectoryNotFoundException("Repo root (WarehouseAssistant.sln) not found."), .. relative]);
    }
}
