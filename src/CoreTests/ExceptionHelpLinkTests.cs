using JasperFx;
using JasperFx.MultiTenancy;
using Shouldly;

namespace CoreTests;

/// <summary>
///     jasperfx#1341: an exception links to its public error-reference page through HelpLink and through the last
///     line of its message, which is what a log line or a dead letter keeps.
/// </summary>
public class ExceptionHelpLinkTests
{
    private const string Page = "https://shared-libs.jasperfx.net/errors/some-exception";

    [Fact]
    public void appends_the_see_line_as_the_last_line()
    {
        ExceptionHelpLink.AppendTo("Something broke.", Page)
            .ShouldBe("Something broke." + Environment.NewLine + "See " + Page);
    }

    [Fact]
    public void never_appends_the_same_line_twice()
    {
        var once = ExceptionHelpLink.AppendTo("Something broke.", Page);

        ExceptionHelpLink.AppendTo(once, Page).ShouldBe(once);
    }

    [Fact]
    public void trailing_whitespace_does_not_leave_a_blank_line_before_the_link()
    {
        ExceptionHelpLink.AppendTo("Line one" + Environment.NewLine, Page)
            .ShouldBe("Line one" + Environment.NewLine + "See " + Page);
    }

    [Fact]
    public void no_help_link_leaves_the_message_alone()
    {
        ExceptionHelpLink.AppendTo("Something broke.", null).ShouldBe("Something broke.");
        ExceptionHelpLink.AppendTo("Something broke.", "").ShouldBe("Something broke.");
    }

    [Fact]
    public void an_empty_message_is_just_the_link()
    {
        ExceptionHelpLink.AppendTo(null, Page).ShouldBe("See " + Page);
    }

    [Fact]
    public void the_error_reference_lives_on_the_shared_libs_site()
    {
        ExceptionHelpLink.JasperFxErrorReference.ShouldBe("https://shared-libs.jasperfx.net/errors/");
    }

    [Fact]
    public void concurrency_exception_links_to_its_page_from_every_constructor()
    {
        const string page = "https://shared-libs.jasperfx.net/errors/concurrency-exception";

        Exception[] all =
        [
            new ConcurrencyException(typeof(string), 1),
            new ConcurrencyException("stale", typeof(string), 1),
            new ConcurrencyException("stale"),
            new ConcurrencyException("stale", new InvalidOperationException())
        ];

        foreach (var ex in all)
        {
            ex.HelpLink.ShouldBe(page);
            ex.Message.ShouldEndWith(Environment.NewLine + "See " + page);
        }
    }

    [Fact]
    public void a_subclass_without_a_page_of_its_own_links_to_its_base_page()
    {
        // A store's own concurrency subclass (a saga or document version conflict) lands on the family page.
        var ex = new SagaishConcurrencyException();

        ex.HelpLink.ShouldBe("https://shared-libs.jasperfx.net/errors/concurrency-exception");
        ex.Message.ShouldBe("Saga 3 was modified concurrently" + Environment.NewLine +
                            "See https://shared-libs.jasperfx.net/errors/concurrency-exception");
    }

    [Fact]
    public void a_subclass_with_a_page_of_its_own_replaces_the_link_rather_than_adding_a_second()
    {
        var ex = new LinkedConcurrencyException();

        ex.HelpLink.ShouldBe(Page);
        ex.Message.ShouldBe("Saga 3 was modified concurrently" + Environment.NewLine + "See " + Page);
    }

    [Fact]
    public void unknown_tenant_id_links_to_its_page()
    {
        var ex = new UnknownTenantIdException("acme", ["globex"]);

        ex.HelpLink.ShouldBe("https://shared-libs.jasperfx.net/errors/unknown-tenant-id-exception");
        ex.Message.ShouldBe(
            "Unknown tenant id 'acme'. It knows: globex. Register the tenant with the tenancy source this store uses, check the id's casing against the store's TenantIdStyle, and note that a disabled tenant is reported the same way on stores that do not distinguish it."
            + Environment.NewLine + "See https://shared-libs.jasperfx.net/errors/unknown-tenant-id-exception");
    }

    [Fact]
    public void disabled_tenant_links_to_its_own_page_not_the_unknown_tenant_page()
    {
        var ex = new DisabledTenantException("acme");

        ex.HelpLink.ShouldBe("https://shared-libs.jasperfx.net/errors/disabled-tenant-exception");
        ex.Message.ShouldNotContain("unknown-tenant-id-exception");
    }

    [Fact]
    public void someone_who_clears_the_help_link_gets_the_bare_message()
    {
        var ex = new ConcurrencyException("stale") { HelpLink = null };

        ex.Message.ShouldBe("stale");
    }

    private class SagaishConcurrencyException() : ConcurrencyException("Saga 3 was modified concurrently");

    private class LinkedConcurrencyException : ConcurrencyException
    {
        public LinkedConcurrencyException() : base("Saga 3 was modified concurrently")
        {
            HelpLink = Page;
        }
    }
}
