using KuoSupplyBridge.Adapters;
using Meitou.Simulation;
using Xunit;

namespace OpenArms.Slavery
{
    internal sealed class CaptiveLedger
    {
        readonly SortedDictionary<ulong, string> _records = [];
        public IReadOnlyDictionary<ulong, string> Records => _records;
        public List<ulong> Released { get; } = [];

        public void Seed(ulong id, string name) => _records[id] = name;

        // Matches OpenArms.Slavery.CaptiveLedger private Release(ulong) signature (throws if absent).
        void Release(ulong id)
        {
            _ = _records[id];
            _records.Remove(id);
            Released.Add(id);
        }
    }

    internal sealed class CaptiveSystem(CaptiveLedger ledger)
    {
        public string LedgerSummary => $"count={ledger.Records.Count}";
    }
}

namespace OpenArms.Overseeing
{
    internal sealed class Pen(string cage)
    {
        public string Cage { get; } = cage;
        public ulong Slave { get; set; }
        public ulong Checked { get; set; }
        public bool Away { get; set; }
        public double LoanUntil { get; set; } = double.NaN;
        public ulong Borrower { get; set; }
        public bool OnLoan => !double.IsNaN(LoanUntil);
    }

    internal sealed class Desk(string site)
    {
        public string Site { get; } = site;
        public List<Pen> Pens { get; } = [];
    }

    internal sealed class OverseerBoard
    {
        readonly SortedDictionary<string, Desk> _desks = new(StringComparer.Ordinal);
        readonly SortedDictionary<string, Pen> _loose = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, Desk> Desks => _desks;
        public IReadOnlyDictionary<string, Pen> Loose => _loose;
        public IEnumerable<Pen> AllPens => _desks.Values.SelectMany(d => d.Pens).Concat(_loose.Values);

        public Desk AddDesk(string site)
        {
            var desk = new Desk(site);
            _desks[site] = desk;
            return desk;
        }

        public void AddLoose(Pen pen) => _loose[pen.Cage] = pen;
    }

    internal sealed class OverseerSystem
    {
        public OverseerBoard Board { get; } = new();
        public IReadOnlySet<string> Run { get; set; } = new HashSet<string>(StringComparer.Ordinal);
    }
}

namespace OpenArms.Rebellion
{
    internal sealed class RebellionSystem
    {
        public List<ulong> Quelled { get; } = [];

        public bool Quell(ulong slave)
        {
            Quelled.Add(slave);
            return true;
        }
    }
}

namespace KuoSupplyBridge.Tests
{
    public sealed class OpenArmsUnificationTests
    {
        [Fact]
        public void OpenArmsReflection_BindsSystems_ChecksOutOrOnLoan_AndReleasesExportedCaptiveCleanly()
        {
            var ledger = new OpenArms.Slavery.CaptiveLedger();
            ledger.Seed(101UL, "Bandit A");
            ledger.Seed(202UL, "Bandit B");

            var captiveSys = new OpenArms.Slavery.CaptiveSystem(ledger);
            var overseerSys = new OpenArms.Overseeing.OverseerSystem();
            var desk = overseerSys.Board.AddDesk("desk-1");

            var deskPenIdle = new OpenArms.Overseeing.Pen("cage-idle")
            {
                Slave = 101UL,
                Checked = 101UL,
                Away = false,
                LoanUntil = double.NaN,
                Borrower = 0UL,
            };
            var deskPenAway = new OpenArms.Overseeing.Pen("cage-away")
            {
                Slave = 202UL,
                Checked = 202UL,
                Away = true,
                LoanUntil = double.NaN,
                Borrower = 0UL,
            };
            var loosePenLoaned = new OpenArms.Overseeing.Pen("cage-loose")
            {
                Slave = 303UL,
                Checked = 303UL,
                Away = false,
                LoanUntil = 48.0,
                Borrower = 999UL,
            };
            desk.Pens.Add(deskPenIdle);
            desk.Pens.Add(deskPenAway);
            overseerSys.Board.AddLoose(loosePenLoaned);
            overseerSys.Run = new HashSet<string>(StringComparer.Ordinal) { "cage-idle", "cage-away" };

            var rebellionSys = new OpenArms.Rebellion.RebellionSystem();

            var logs = new List<string>();
            var adapter = new OpenArmsReflectionSource(logs.Add);

            Assert.True(adapter.TryBindSystems([captiveSys, overseerSys, rebellionSys]));
            Assert.True(adapter.IsBound);
            Assert.Contains("captive-ledger", adapter.StatusText);
            Assert.Contains("overseer-board+run", adapter.StatusText);
            Assert.Contains("quell", adapter.StatusText);

            // Out / on-loan detection
            Assert.False(adapter.IsSlaveOutOrOnLoan(0UL));
            Assert.False(adapter.IsSlaveOutOrOnLoan(101UL));
            Assert.True(adapter.IsSlaveOutOrOnLoan(202UL));
            Assert.True(adapter.IsSlaveOutOrOnLoan(303UL));
            Assert.False(adapter.IsSlaveOutOrOnLoan(404UL));

            // Export cleanup for tracked captive 101UL
            adapter.ReleaseExportedCaptive(101UL);
            Assert.Contains(101UL, rebellionSys.Quelled);
            Assert.Contains(101UL, ledger.Released);
            Assert.False(ledger.Records.ContainsKey(101UL));
            Assert.True(ledger.Records.ContainsKey(202UL));

            // Desk pen stays attached to desk, only slave fields reset
            Assert.Equal(2, desk.Pens.Count);
            Assert.Equal(0UL, deskPenIdle.Slave);
            Assert.Equal(0UL, deskPenIdle.Checked);
            Assert.False(deskPenIdle.Away);
            Assert.True(double.IsNaN(deskPenIdle.LoanUntil));
            Assert.Equal(0UL, deskPenIdle.Borrower);

            // Other desk pen untouched
            Assert.Equal(202UL, deskPenAway.Slave);
            Assert.True(deskPenAway.Away);

            // Release loose loaned pen 303UL (not in CaptiveLedger -> must not throw)
            adapter.ReleaseExportedCaptive(303UL);
            Assert.Contains(303UL, rebellionSys.Quelled);
            Assert.Equal(0UL, loosePenLoaned.Slave);
            Assert.Equal(0UL, loosePenLoaned.Checked);
            Assert.False(loosePenLoaned.Away);
            Assert.True(double.IsNaN(loosePenLoaned.LoanUntil));
            Assert.Equal(0UL, loosePenLoaned.Borrower);
        }

        [Fact]
        public void OpenArmsReflection_WhenUnbound_FailsSafe()
        {
            var adapter = new OpenArmsReflectionSource(_ => { });
            Assert.False(adapter.IsBound);
            Assert.False(adapter.IsSlaveOutOrOnLoan(123UL));
            adapter.ReleaseExportedCaptive(123UL); // No exception
        }

        [Fact]
        public void ExportCandidates_DeduplicatesMergesAndEnforcesAllFilters()
        {
            var fiefdom = new[]
            {
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(1, 0), 1001UL, "Fiefdom Marked", "cage-f1"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(2, 0), 1002UL, "Fiefdom Unmarked", "cage-f2"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(3, 0), 1003UL, "Fiefdom Out", "cage-f3"),
            };

            var cageScan = new[]
            {
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(1, 0), 1001UL, "Dup Fiefdom", "cage-f1"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(4, 0), 1004UL, "OA Desk Marked", "cage-oa1"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(5, 0), 1005UL, "OA Desk Unmarked", "cage-oa2"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(6, 0), 1006UL, "OA On Loan", "cage-oa3"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(7, 0), 0UL, "No LastingId", "cage-oa4"),
                new KuoSupplyBridgeSystem.ExportCandidate(new CharacterId(8, 0), 1008UL, "No CageSite", ""),
            };

            var marked = new HashSet<ulong> { 1001UL, 1003UL, 1004UL, 1006UL, 1008UL };
            var outOrOnLoan = new HashSet<ulong> { 1003UL, 1006UL };

            var merged = KuoSupplyBridgeSystem.MergeAndFilterExportCandidates(
                fiefdom,
                cageScan,
                marked,
                id => outOrOnLoan.Contains(id));

            Assert.Equal(2, merged.Count);
            Assert.Equal(1001UL, merged[0].LastingId);
            Assert.Equal("Fiefdom Marked", merged[0].Name);
            Assert.Equal(1004UL, merged[1].LastingId);
            Assert.Equal("OA Desk Marked", merged[1].Name);
        }

        [Fact]
        public void CanMarkForSale_EnforcesSafetyGuardsIncludingOutOrOnLoan()
        {
            Assert.True(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 5, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: false, isAnimal: false, isOutOrOnLoan: false, out var reason));
            Assert.Null(reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: true, captiveFaction: 5, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: false, isAnimal: false, isOutOrOnLoan: false, out reason));
            Assert.Contains("player", reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 2, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: false, isAnimal: false, isOutOrOnLoan: false, out reason));
            Assert.Contains("faction 2", reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 5, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: true, isAnimal: false, isOutOrOnLoan: false, out reason));
            Assert.Contains("dead", reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 5, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: false, isAnimal: true, isOutOrOnLoan: false, out reason));
            Assert.Contains("animal", reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 5, ownerFaction: 2, slaveState: 1, slaveOwner: 2,
                isDead: false, isAnimal: false, isOutOrOnLoan: false, out reason));
            Assert.Contains("enslaved worker", reason);

            Assert.False(KuoSupplyBridgeSystem.CanMarkForSale(
                isPlayer: false, captiveFaction: 5, ownerFaction: 2, slaveState: 0, slaveOwner: 0,
                isDead: false, isAnimal: false, isOutOrOnLoan: true, out reason));
            Assert.Contains("out working or on loan", reason);
        }
    }
}
