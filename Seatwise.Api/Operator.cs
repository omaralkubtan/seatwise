using Dapper;
using Npgsql;

namespace Seatwise;

// Commands are intentionally available only to the operator of this local demo.
public static class Operator
{
    public static async Task Run(string[] args, NpgsqlDataSource db)
    {
        if (args is ["issue", "alex" or "jamie" or "staff"])
        {
            Console.WriteLine(await new Access(db).Issue(args[1]));
            return;
        }
        if (args is ["simulate", "alex" or "jamie", var scenario])
        {
            if (scenario is not ("offline" or "no-response")) SimulatedPayment.Create(scenario);
            await using var connection = await db.OpenConnectionAsync();
            await connection.ExecuteAsync("""
                INSERT INTO provider_scenarios(student_id,scenario) VALUES (@id,@scenario)
                ON CONFLICT (student_id) DO UPDATE SET scenario=excluded.scenario
                """, new { id = Access.StudentId(args[1]), scenario });
            Console.WriteLine("Next new payment configured.");
            return;
        }
        Console.Error.WriteLine("Use issue <alex|jamie|staff> or simulate <alex|jamie> <scenario>.");
        Environment.ExitCode = 2;
    }
}
