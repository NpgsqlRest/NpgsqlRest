namespace NpgsqlRestTests;

public static partial class Database
{
    public static void MoneyTests()
    {
        script.Append("""
        create function money_rows() returns table (id int, price money) language sql
        as $$ select * from (values (1, 1234.5::money), (2, null::money)) t(id, price) $$;
        comment on function money_rows() is 'HTTP GET';

        create function money_value() returns money language sql as $$ select 1234.5::money $$;
        comment on function money_value() is 'HTTP GET';

        create function money_array() returns table (prices money[]) language sql as $$ select array[1.5::money, 2::money] $$;
        comment on function money_array() is 'HTTP GET';

        create type money_item as (label text, price money);
        create function money_items() returns table (items money_item[]) language sql
        as $$ select array[row('a', 1.5::money)::money_item] $$;
        comment on function money_items() is 'HTTP GET';

        create function money_echo(_price money) returns table (price money) language sql as $$ select _price $$;
        comment on function money_echo(money) is 'HTTP POST';
        """);
    }
}

// A money value is written by PostgreSQL as text ("$1,234.50"), so in JSON it is a string. It used to be written
// without quotes, which made the whole response invalid JSON.
[Collection("TestFixture")]
public class MoneyTests(TestFixture test)
{
    private async Task<string> Answered(HttpMethod method, string path, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        using var response = await test.Client.SendAsync(request);
        return $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {await response.Content.ReadAsStringAsync()}";
    }

    [Fact]
    public async Task Money_column_is_a_json_string()
    {
        (await Answered(HttpMethod.Get, "/api/money-rows")).Should().Be(
            """200 application/json [{"id":1,"price":"$1,234.50"},{"id":2,"price":null}]""");
    }

    [Fact]
    public async Task Money_value_is_text()
    {
        (await Answered(HttpMethod.Get, "/api/money-value")).Should().Be("200 text/plain $1,234.50");
    }

    [Fact]
    public async Task Money_array_is_an_array_of_strings()
    {
        (await Answered(HttpMethod.Get, "/api/money-array")).Should().Be(
            """200 application/json [{"prices":["$1.50","$2.00"]}]""");
    }

    [Fact]
    public async Task Money_field_of_a_composite_value_is_a_string()
    {
        (await Answered(HttpMethod.Get, "/api/money-items")).Should().Be(
            """200 application/json [{"items":[{"label":"a","price":"$1.50"}]}]""");
    }

    [Fact]
    public async Task Money_parameter_is_a_number()
    {
        (await Answered(HttpMethod.Post, "/api/money-echo", """{"price": 12.5}""")).Should().Be(
            """200 application/json [{"price":"$12.50"}]""");
    }

    [Fact]
    public async Task Money_parameter_is_also_accepted_as_a_decimal_in_a_string()
    {
        (await Answered(HttpMethod.Post, "/api/money-echo", """{"price": "12.5"}""")).Should().Be(
            """200 application/json [{"price":"$12.50"}]""");
    }
}
