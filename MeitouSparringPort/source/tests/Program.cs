using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Meitou.Data;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Replication;
using SparringMeitou;
using SparCommand = SparringMeitou.SparCommand;

static class Program
{
    static void Main()
    {
        AssemblyLoadContext.Default.Resolving+=(_,n)=>
        {
            string path=Path.Combine(Environment.GetEnvironmentVariable("MEITOU_RUNTIME")!,n.Name+".dll");
            return File.Exists(path)?AssemblyLoadContext.Default.LoadFromAssemblyPath(path):null;
        };
        Run();
    }
    static void Check(bool ok,string detail){if(!ok)throw new Exception(detail);}
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Run()
    {
        var data=PopulationData.Create(new GameDatabase(),[]);
        var system=new SparSystem(data,null);
        using var world=new World(new WorldSettings{Seed=7,PublishSnapshots=false},new OpenGroundWalkability((_,_)=>300),[system]);
        world.Player.Faction=1;
        typeof(PlayerRoster).GetMethod("AddFaction",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(world.Players,[2]);
        var add=typeof(PlayerRoster).GetMethod("AddSeat",BindingFlags.Instance|BindingFlags.NonPublic,null,[typeof(PlayerFaction),typeof(string),typeof(string)],null)!;
        var faction=world.Players.Seat(0)!.Faction;
        var p1=(PlayerSeat)add.Invoke(world.Players,[faction,"player1","One"])!;
        var p2=(PlayerSeat)add.Invoke(world.Players,[faction,"player2","Two"])!;
        var restore=typeof(FactionRoles).GetMethod("RestoreControl",BindingFlags.Instance|BindingFlags.NonPublic)!;
        restore.Invoke(faction.Roles,[11,new[]{p1.MemberKey}]); restore.Invoke(faction.Roles,[12,new[]{p2.MemberKey}]);
        var race=new RaceData();
        CharacterId Spawn(int side,int squad)=>world.Characters.Spawn(new CharacterHot(),new CharacterCold
        {Name="Fighter",Faction=side,IsPlayer=true,SquadId=squad,Race=race,Stats=new CharacterStats(),Medical=MedicalState.Create(race,50),Fighter=new Fighter(null)},0);
        var a=Spawn(1,11); var b=Spawn(1,12); var c=Spawn(1,11); var enemy=Spawn(2,20);
        Check(!faction.Roles.MayControl(12,p1.MemberKey),"fixture: player one cannot directly control player two's squad");

        var mods=new ModCommands();
        mods.Add(ModCommandType.Of("SparringMeitou","auto-spar",new AutoSpar.Codec(),AutoSpar.MayStart));
        mods.Add(ModCommandType.Of("SparringMeitou","spar",new Multiplayer.StartCodec(),(w,x)=>Multiplayer.MayStart(w,x,[x.A],[x.B])));
        mods.Add(ModCommandType.Of("SparringMeitou","team-spar",new Multiplayer.TeamCodec(),(w,x)=>SparSystem.ValidTeams(x.A,x.B)&&Multiplayer.MayStart(w,x,x.A,x.B)));
        mods.Add(ModCommandType.Of("SparringMeitou","stop",new Multiplayer.StopCodec(),(w,x)=>w.Players.SeatOf(x) is {} seat&&system.MayStop(w,seat,x.Who)));
        var wire=new CommandWire(mods); var gate=new CommandGate(wire);
        SimCommand Send(SimCommand command,int seat)
        {
            using var writer=new WireWriter();wire.Encode(writer,command);
            var reader=new WireReader();reader.Reset(writer.Written.ToArray());
            Check(wire.TryDecode(reader,seat,out var read,out var error),error??"decode");return read!;
        }
        var start=Send(new SparCommand(a,b){Tick=0,Seat=99},p1.Id);
        var verdict=gate.Admit(world,start,out var admitted);
        Check(start.Seat==p1.Id&&verdict==CommandVerdict.Accepted,"same faction, different players can spar");
        Check(gate.Admit(world,Send(new SparCommand(a,enemy){Tick=0},p1.Id),out _)!=CommandVerdict.Accepted,"other factions excluded");
        Check(gate.Admit(world,Send(new SparCommand(b,a){Tick=0},p1.Id),out _)!=CommandVerdict.Accepted,"initiator must control selected side");
        system.Inputs(world,[admitted]);
        Check(system.Fighters.ContainsKey(a)&&system.Fighters.ContainsKey(b),"spar starts on authoritative system");
        Console.WriteLine("PASS: start transport, sender identity and same-faction sparring across different players' controlled squads");

        SparNetworkView Roundtrip()
        {
            var snapshot=(SparNetworkView)system.Publish(world);var codec=new Multiplayer.ViewCodec();
            using var stream=new MemoryStream();using(var writer=new BinaryWriter(stream,System.Text.Encoding.UTF8,true))codec.Write(writer,snapshot);
            stream.Position=0;return codec.Read(new BinaryReader(stream));
        }
        Multiplayer.Accept(Roundtrip()); SparSystem.Current=null;
        Check(Multiplayer.View!.Opponents[a]==b&&SparringApi.OpponentOf(b)==a,"client receives opponent state without local simulation");
        var target=new CharacterSnapshot(b,null,default,0,[]);
        typeof(CharacterSnapshot).GetProperty("IsPlayer")!.SetValue(target,true);
        SimCommand? clicked=null;
        var context=new UiMenuContext(target,[a],default,()=>false,()=>world.Tick,x=>clicked=x);
        var rows=SparringMod.Rows(context).ToArray();
        Check(rows.Length==1&&rows[0].Caption=="Stop Sparring","remote menu offers stop");
        var stop=Send(new StopSparCommand(a){Tick=world.Tick},p2.Id);
        Check(gate.Admit(world,stop,out admitted)==CommandVerdict.Accepted,"other participant's player may stop");
        world.Commands.Enqueue(admitted);long tick=world.Tick;world.ApplyPausedInterfaceCommands();
        Check(world.Tick==tick&&system.Fighters.Count==0,"stop works while paused");
        Multiplayer.Accept(Roundtrip());Check(Multiplayer.View!.Opponents.Count==0,"client clears ended spar");
        Console.WriteLine("PASS: replicated client stop menu and either participant stopping, including while paused");

        typeof(CharacterSnapshot).GetProperty("Faction")!.SetValue(target,1);
        typeof(CharacterSnapshot).GetProperty("Body")!.SetValue(target,new BodyStatus(1,1,1,false,false));
        var lead=new CharacterSnapshot(a,null,default,0,[]);
        typeof(CharacterSnapshot).GetProperty("Faction")!.SetValue(lead,1);
        SparringMod.Shown=new WorldSnapshot(world.Tick,[lead,target]) { Viewer=new SeatView { Faction=1 } };
        Check(SparringMod.Rows(context).Any(r=>r.Caption=="Spar"),"same-faction players retain direct spar menu");
        typeof(CharacterSnapshot).GetProperty("Faction")!.SetValue(target,2);
        Check(!SparringMod.Rows(context).Any(r=>r.Caption=="Spar"),"other clans use native spar offers without duplicate Spar");
        SparringMod.Shown=null;
        Check(!SparringMod.Rows(context).Any(r=>r.Caption=="Spar"),"no direct spar before client snapshot arrives");
        Console.WriteLine("PASS: direct spar menu is restricted to viewer faction");

        var teams=Send(new TeamSparCommand([a,c],[b]){Tick=world.Tick},p1.Id);
        Check(gate.Admit(world,teams,out admitted)==CommandVerdict.Accepted,"team request admitted");
        world.Commands.Enqueue(admitted);world.ApplyPausedInterfaceCommands();
        Check(system.Fighters.Count==3,"team spar starts");
        Multiplayer.Accept(Roundtrip());
        Check(Multiplayer.View!.TeamOpponents[a].SequenceEqual(new[]{b})&&Multiplayer.View.TeamOpponents[b].Length==2,"team rosters replicated");
        Console.WriteLine("PASS: team spar transport/start and replicated team membership");

        system.Inputs(world,[new StopSparCommand(a){Tick=world.Tick,Seat=p1.Id}]);
        var auto=Send(new AutoSparCommand([a,b,c]){Tick=world.Tick},p1.Id);
        Check(gate.Admit(world,auto,out admitted)==CommandVerdict.Accepted,"automatic teams allow same-faction players");
        world.Commands.Enqueue(admitted);world.ApplyPausedInterfaceCommands();
        Check(system.Fighters.Count==3,"automatic team spar starts while paused");
        Check(gate.Admit(world,Send(new AutoSparCommand([a,enemy]){Tick=world.Tick},p1.Id),out _)!=CommandVerdict.Accepted,"automatic spar excludes other factions");
        var balanced=AutoSpar.Balance(new[]{(new CharacterId(100,0),100f),(new CharacterId(101,0),90f),
            (new CharacterId(102,0),50f),(new CharacterId(103,0),20f),(new CharacterId(104,0),10f)});
        Check(balanced.A.Length==3&&balanced.B.Length==2&&balanced.A.Contains(new CharacterId(104,0)),"odd fighter joins weaker team");
        Console.WriteLine("PASS: automatic team transport, paused start, faction permissions and odd fighter balancing");
        SquadsSparButton.Install(new HarmonyLib.Harmony("sparring.squads-compatibility-check"));
        var canvasType=typeof(UiHost).Assembly.GetType("Meitou.Game.Ui.Kit.KitCanvas",true)!;
        var button=canvasType.GetMethod("ForgedButton")!;
        var buttonArgs=SquadsSparButton.WithOptionalDefaults(button,1UL,new Meitou.Data.Ui.UiRect(0,0,132,40),"Spar",false,false,false,12f,true,"tip");
        Check(buttonArgs.Length==button.GetParameters().Length,"reflected button receives every installed parameter");
        for(int i=9;i<buttonArgs.Length;i++) Check(Equals(buttonArgs[i],button.GetParameters()[i].DefaultValue),"new optional button argument uses engine default");
        Console.WriteLine("PASS: Squads button reflection supplies optional arguments from installed engine signature");
        var stops=SquadsSparButton.StopOrders([a,b,a],world.Tick);
        Check(stops.Length==2 && stops[0].Who==a && stops[1].Who==b && stops.All(c=>c.Tick==world.Tick),
            "Squads stop button queues one current-tick stop per selected fighter");
        Check(SquadsSparButton.StopOrders([],world.Tick).Length==0,"empty selection queues no stops");
        Check(SquadsSparButton.CanStop([a],system.ApiView),"Stop enabled for a selected active fighter");
        Check(!SquadsSparButton.CanStop([enemy],system.ApiView) && !SquadsSparButton.CanStop([],system.ApiView),
            "Stop disabled for idle or empty selection");
        Check(!SquadsSparButton.CanStop([a],SparSystem.SparApiView.Empty),"Stop disabled when nobody is sparring");
        Console.WriteLine("PASS: Squads stop selection uses existing multiplayer stop commands");

        RunDedicatedClansPrisoners(data);
    }

    static void RunDedicatedClansPrisoners(PopulationData data)
    {
        var system = new SparSystem(data, null);
        using var world = new World(new WorldSettings { Seed = 19, PublishSnapshots = false }, new OpenGroundWalkability((_, _) => 300), [system]);
        // Dedicated server in FreeClans mode: Seat 0 is an empty ghost faction (-1, empty PlayerId).
        world.Players.Mode = PlayerMode.FreeClans;
        var addFaction = typeof(PlayerRoster).GetMethod("AddFaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var addSeat = typeof(PlayerRoster).GetMethod("AddSeat", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(PlayerFaction), typeof(string), typeof(string)], null)!;
        var clan1 = (PlayerFaction)addFaction.Invoke(world.Players, [1])!;
        var clan2 = (PlayerFaction)addFaction.Invoke(world.Players, [2])!;
        var seat1 = (PlayerSeat)addSeat.Invoke(world.Players, [clan1, "clan1-player", "Clan One"])!;
        var seat2 = (PlayerSeat)addSeat.Invoke(world.Players, [clan2, "clan2-player", "Clan Two"])!;
        Check(world.Player.Faction == -1 && world.Players.Seat(0)!.Faction.Index == -1, "fixture: Seat 0 is an empty ghost faction");

        var race = new RaceData();
        CharacterId SpawnChar(string name, int faction, bool isPlayer, System.Numerics.Vector3 pos) =>
            world.Characters.Spawn(new CharacterHot { Position = pos }, new CharacterCold
            {
                Name = name, Faction = faction, IsPlayer = isPlayer, SquadId = faction * 10,
                Race = race, Stats = new CharacterStats(), Medical = MedicalState.Create(race, 50), Fighter = new Fighter(null)
            }, 0);

        var c1f = SpawnChar("C1 Fighter", 1, true, new(0, 300, 0));
        var c1Guard = SpawnChar("C1 Guard", 1, true, new(5, 300, 0));
        var c1p = SpawnChar("C1 Prisoner", 10, false, new(0, 300, 0));
        var c2f = SpawnChar("C2 Fighter", 2, true, new(100, 300, 0));
        var c2Guard = SpawnChar("C2 Guard", 2, true, new(105, 300, 0));
        var c2p = SpawnChar("C2 Prisoner", 10, false, new(100, 300, 0));
        var npcP = SpawnChar("NPC Prisoner", 10, false, new(200, 300, 0));

        // Register real cages: Clan 1 direct cage, Clan 2 building-owned cage (cage.Owner=10, building owner=2), and NPC cage.
        var indexBuilding = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetMethod("IndexBuilding", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var propsField = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetField("_properties", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var propsDict = (System.Collections.IDictionary)propsField.GetValue(world.Fixtures)!;
        var propType = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetNestedType("Property", BindingFlags.NonPublic)!;
        void OwnBuilding(string buildingKey, int ownerFaction)
        {
            var prop = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(propType);
            propType.GetProperty("Owner")!.SetValue(prop, ownerFaction);
            propType.GetProperty("Purchased")!.SetValue(prop, true);
            propsDict[buildingKey] = prop;
            var dropOwned = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetMethod("DropOwnedLists", BindingFlags.Instance | BindingFlags.NonPublic)!;
            dropOwned.Invoke(world.Fixtures, null);
        }

        var cage1 = new Meitou.Simulation.Locks.Fixture { Id = "cage-c1", Building = "bld-c1", Kind = Meitou.Simulation.Locks.FixtureKind.Cage, Owner = 1, Position = new(0, 300, 0) };
        var cage2 = new Meitou.Simulation.Locks.Fixture { Id = "cage-c2", Building = "bld-c2", Kind = Meitou.Simulation.Locks.FixtureKind.Cage, Owner = 10, Position = new(100, 300, 0) };
        var cageNpc = new Meitou.Simulation.Locks.Fixture { Id = "cage-npc", Building = "bld-npc", Kind = Meitou.Simulation.Locks.FixtureKind.Cage, Owner = 10, Position = new(200, 300, 0) };
        indexBuilding.Invoke(world.Fixtures, ["bld-c1", new List<Meitou.Simulation.Locks.Fixture> { cage1 }]);
        indexBuilding.Invoke(world.Fixtures, ["bld-c2", new List<Meitou.Simulation.Locks.Fixture> { cage2 }]);
        indexBuilding.Invoke(world.Fixtures, ["bld-npc", new List<Meitou.Simulation.Locks.Fixture> { cageNpc }]);
        OwnBuilding("bld-c2", 2);

        Check(world.Fixtures.Imprison(world, c1p, cage1), "fixture: lock c1p in Clan 1 cage");
        Check(world.Fixtures.Imprison(world, c2p, cage2), "fixture: lock c2p in Clan 2 building-owned cage");
        Check(world.Fixtures.Imprison(world, npcP, cageNpc), "fixture: lock npcP in NPC cage");

        var results = new List<PrisonerBoutResult>();
        void OnEnd(PrisonerBoutResult r) => results.Add(r);
        SparringApi.PrisonerBoutEnded += OnEnd;
        try
        {
            system.Ready(world, false);
            system.SlowWorld(world);
            var view = (SparNetworkView)system.Publish(world);
            Multiplayer.Accept(view);

            Check(system.ApiView.Candidates.ContainsKey(c1p) && system.ApiView.Candidates[c1p].Faction == 1, "Clan 1 prisoner published with faction 1");
            Check(system.ApiView.Candidates.ContainsKey(c2p) && system.ApiView.Candidates[c2p].Faction == 2, "Clan 2 building-owned prisoner published with faction 2");
            Check(!system.ApiView.Candidates.ContainsKey(npcP), "NPC prisoner excluded from candidates");

            var codec = new Multiplayer.ViewCodec();
            using (var ms = new MemoryStream())
            {
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) codec.Write(bw, view);
                ms.Position = 0;
                var rt = codec.Read(new BinaryReader(ms));
                var c2Entry = rt.Fighters.Single(f => f.Id == c2p);
                Check(c2Entry.Candidate?.Faction == 2, "ViewCodec round-trips Candidate.Faction");
            }

            var circleRules = new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new(0, 300, 0), Announce = false };
            var circleRules2 = new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new(100, 300, 0), Announce = false };
            Check(SparringApi.CanStartPrisonerBout(c1f, c1p, circleRules, out _), "CanStartPrisonerBout allows Clan 1 own fighter vs own prisoner");
            Check(SparringApi.CanStartPrisonerBout(c2f, c2p, circleRules2, out _), "CanStartPrisonerBout allows Clan 2 own fighter vs own building-owned prisoner");
            Check(!SparringApi.CanStartPrisonerBout(c1f, c2p, circleRules, out _), "CanStartPrisonerBout rejects Clan 1 fighter vs Clan 2 prisoner");
            Check(!SparringApi.CanStartPrisonerBout(c1p, c2p, circleRules, out _), "CanStartPrisonerBout rejects cross-clan prisoners");

            // Cross-clan & invalid-seat hijack attempts must all be refused.
            long badId = 1000;
            void ExpectRefused(CharacterId x, CharacterId y, int seat, PrisonerBoutRules rules, string label)
            {
                long id = ++badId;
                results.Clear();
                system.Inputs(world, [new PrisonerBoutCommand(id, x, y, rules) { Tick = world.Tick, Seat = seat }]);
                Check(results.Count == 1 && results[0].Id == id && results[0].Reason == SparEndReason.Refused, label);
                Check(!SparringApi.IsPrisonerBoutRunning(id), label + " (not running)");
            }
            ExpectRefused(c1f, c2p, seat1.Id, circleRules, "Clan 1 cannot bout Clan 2 prisoner");
            ExpectRefused(c2f, c2p, seat1.Id, circleRules2, "Clan 1 cannot start Clan 2 bout");
            ExpectRefused(c1p, c2p, seat1.Id, circleRules, "Clan 1 cannot match prisoners from two clans");
            ExpectRefused(c1f, npcP, seat1.Id, circleRules, "Clan 1 cannot bout NPC prisoner");
            ExpectRefused(c1f, c2p, 0, circleRules, "Unseated ghost Seat 0 cannot start cross-clan bout");
            ExpectRefused(c1f, c1p, 99, circleRules, "Invalid explicit seat 99 refused");
            ExpectRefused(c1f, c1p, -1, circleRules, "Invalid explicit seat -1 refused");
            Console.WriteLine("PASS: dedicated-server FreeClans rejects cross-clan, NPC, and invalid-seat prisoner bouts");

            // Start Clan 1 own bout and Clan 2 own building-owned cage bout.
            long b1 = 2001, b2 = 2002;
            system.Inputs(world, [
                new PrisonerBoutCommand(b1, c1f, c1p, circleRules) { Tick = world.Tick, Seat = seat1.Id },
                new PrisonerBoutCommand(b2, c2f, c2p, circleRules2) { Tick = world.Tick, Seat = seat2.Id },
            ]);
            system.SlowWorld(world); // Opens cages (fighters are already inside circles).
            Check(system.ApiView.Running.Contains(b1) && system.ApiView.Running.Contains(b2), "both Clan 1 and Clan 2 prisoner bouts start and run");
            Check(!world.Characters.Cold(c1p.Slot)!.IsImprisoned && !world.Characters.Cold(c2p.Slot)!.IsImprisoned, "both clans' prisoners released for bout");

            // Cross-clan Stop protections (StopSparCommand/MayStop and StopPrisonerBoutCommand).
            Check(!system.MayStop(world, seat2, c1p) && !system.MayStop(world, seat2, c1f), "Clan 2 cannot stop Clan 1 prisoner bout via MayStop");
            Check(system.MayStop(world, seat1, c1p) && system.MayStop(world, seat2, c2p), "each clan can stop its own prisoner bout (including building-owned cage)");
            system.Inputs(world, [new StopPrisonerBoutCommand(b1) { Tick = world.Tick, Seat = seat2.Id }]);
            Check(system.ApiView.Running.Contains(b1), "Clan 2 StopPrisonerBoutCommand rejected for Clan 1 bout");

            // Stop menu hidden from rival clan when viewer snapshot is populated.
            system.Publish(world);
            Multiplayer.Accept((SparNetworkView)system.Publish(world));
            var c1pSnap = new CharacterSnapshot(c1p, null, default, 0, []);
            var c2fSnap = new CharacterSnapshot(c2f, null, default, 0, []);
            SparringMod.Shown = new WorldSnapshot(world.Tick, [c1pSnap, c2fSnap]) { Viewer = new SeatView { Faction = 2 } };
            var rivalMenu = new UiMenuContext(c1pSnap, [c2f], default, () => false, () => world.Tick, _ => { });
            Check(!SparringMod.Rows(rivalMenu).Any(), "rival clan does not see Stop Bout verb on Clan 1 prisoner");
            SparringMod.Shown = new WorldSnapshot(world.Tick, [c1pSnap, c2fSnap]) { Viewer = new SeatView { Faction = 1 } };
            Check(SparringMod.Rows(rivalMenu).Any(v => v.Caption == "Stop Bout"), "owning clan sees Stop Bout verb on own prisoner");
            SparringMod.Shown = null;

            // Clan-aware Hooks: Clan 1 bystander/projectile blocked vs Clan 1 prisoner; Clan 2 rival allowed.
            Check(!system.Allows(world, new EngageAsk(world.Tick, c1Guard, c1p, default, Picked: false, Defensive: false)), "Clan 1 bystander cannot auto-engage Clan 1 prisoner");
            Check(system.Allows(world, new EngageAsk(world.Tick, c2Guard, c1p, default, Picked: false, Defensive: false)), "Clan 2 rival can auto-engage Clan 1 prisoner");
            var friendlyShot = new PendingHit { Tick = world.Tick, Attacker = c1Guard, Victim = c1p, Packet = new DamagePacket(10, 0, 0, 0, 1, 0), Source = CombatHitSource.Projectile, Intended = true };
            system.HitLanding(world, ref friendlyShot);
            Check(friendlyShot.Cancelled, "Clan 1 projectile hitting Clan 1 bout prisoner is cancelled");
            var rivalShot = new PendingHit { Tick = world.Tick, Attacker = c2Guard, Victim = c1p, Packet = new DamagePacket(10, 0, 0, 0, 1, 0), Source = CombatHitSource.Projectile, Intended = true };
            system.HitLanding(world, ref rivalShot);
            Check(!rivalShot.Cancelled, "Clan 2 rival projectile hitting Clan 1 bout prisoner is NOT cancelled");
            Console.WriteLine("PASS: dedicated-server FreeClans hooks scope stop/menu/Allows/HitLanding to owning clan");

            // Stopping returns each prisoner to its own clan's cage.
            results.Clear();
            system.Inputs(world, [
                new StopPrisonerBoutCommand(b1) { Tick = world.Tick, Seat = seat1.Id },
                new StopPrisonerBoutCommand(b2) { Tick = world.Tick, Seat = seat2.Id },
            ]);
            Check(results.Count == 2 && results.All(r => r.Reason == SparEndReason.Stopped), "both clans stopped own bouts");
            Check(world.Characters.Cold(c1p.Slot)!.IsImprisoned && world.Characters.Cold(c1p.Slot)!.InWhat == "cage-c1", "Clan 1 prisoner returned to Clan 1 cage");
            Check(world.Characters.Cold(c2p.Slot)!.IsImprisoned && world.Characters.Cold(c2p.Slot)!.InWhat == "cage-c2", "Clan 2 prisoner returned to Clan 2 building-owned cage");

            // Unseated ghost Seat 0 command allowed when BOTH fighters belong to Clan 1.
            long bServer = 2003;
            results.Clear();
            system.Inputs(world, [new PrisonerBoutCommand(bServer, c1f, c1p, circleRules) { Tick = world.Tick, Seat = 0 }]);
            system.SlowWorld(world);
            Check(system.ApiView.Running.Contains(bServer), "server-deferred Seat 0 bout allowed for single clan (Clan 1)");
            // If Clan 1's cage is transferred to Clan 2 mid-bout, PutBack must NOT return Clan 1's prisoner into Clan 2's cage.
            cage1.Owner = 2;
            system.Inputs(world, [new StopPrisonerBoutCommand(bServer) { Tick = world.Tick, Seat = 0 }]);
            Check(!world.Characters.Cold(c1p.Slot)!.IsImprisoned, "PutBack refuses cage transferred to another clan mid-bout");
            Check(world.Player.Faction == -1 && world.Players.Seat(0)!.Faction.Index == -1, "Seat 0 ghost faction remains untouched");
            Console.WriteLine("PASS: dedicated-server FreeClans PutBack ownership & ghost Seat 0 server-deferred bout");
        }
        finally
        {
            SparringApi.PrisonerBoutEnded -= OnEnd;
        }
    }
}


