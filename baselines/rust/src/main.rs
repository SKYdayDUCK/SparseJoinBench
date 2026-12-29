use std::{env, error::Error, fs, hint::black_box, time::Instant};

#[derive(bevy_ecs::component::Component)]
struct X(i32);
#[derive(bevy_ecs::component::Component)]
struct Y(i32);
#[derive(bevy_ecs::component::Component)]
struct Z(i32);

fn value(id: u32, x: &X, y: &Y, z: &Z) -> i64 {
    i64::from(x.0) * i64::from(y.0) + i64::from(z.0) + i64::from(id) + 1
}

struct Fixture {
    universe: usize,
    columns: [Vec<(usize, i32)>; 3],
}

fn parse(data: &[u8]) -> Result<Fixture, &'static str> {
    if data.len() < 16 || data.len() % 4 != 0 {
        return Err("invalid fixture length");
    }
    let mut words = data.chunks_exact(4).map(|b| i32::from_le_bytes(b.try_into().unwrap()));
    let universe = words.next().unwrap() as usize;
    let counts = [(); 3].map(|_| words.next().unwrap() as usize);
    if universe > (1 << 21) || counts.iter().any(|&n| n > universe)
        || words.len() != 2 * counts.iter().sum::<usize>()
    {
        return Err("invalid fixture header or payload length");
    }
    let mut columns = [Vec::new(), Vec::new(), Vec::new()];
    for (column, count) in columns.iter_mut().zip(counts) {
        let mut seen = vec![false; universe];
        column.reserve(count);
        for _ in 0..count {
            let id = words.next().unwrap() as usize;
            if id >= universe || seen[id] {
                return Err("invalid or duplicate entity ID");
            }
            seen[id] = true;
            column.push((id, words.next().unwrap()));
        }
    }
    Ok(Fixture { universe, columns })
}

fn measure(engine: &str, build_ns: u128, hits: usize, iterations: usize, mut query: impl FnMut() -> i64) {
    let mut batch = || {
        let mut sum = 0i64;
        for _ in 0..iterations {
            sum = sum.wrapping_add(black_box(query()));
        }
        sum
    };
    for _ in 0..3 {
        black_box(batch());
    }
    for round in 0..15 {
        let start = Instant::now();
        let checksum = black_box(batch());
        let batch_ns = start.elapsed().as_nanos();
        println!("{engine},{build_ns},{hits},{round},{batch_ns},{iterations},{checksum}");
    }
}

// Bevy 的世界初始化也能分配实体，不能把原始 ID 当作内部实体下标。
#[derive(bevy_ecs::component::Component)]
struct OriginalId(u32);

fn run_bevy(fixture: &Fixture, iterations: usize) {
    use bevy_ecs::world::World;
    use bevy_tasks::{ComputeTaskPool, TaskPoolBuilder};
    use bevy_utils::Parallel;

    let threads = env::var("RAYON_NUM_THREADS")
        .map(|s| s.parse::<usize>().expect("invalid RAYON_NUM_THREADS"))
        .unwrap_or(16)
        .clamp(1, 16);
    ComputeTaskPool::get_or_init(|| TaskPoolBuilder::new().num_threads(threads).build());
    let start = Instant::now();
    let mut world = World::new();
    let ids: Vec<_> = world
        .spawn_batch((0..fixture.universe).map(|id| OriginalId(id as u32)))
        .collect();
    world.insert_batch(fixture.columns[0].iter().map(|&(id, v)| (ids[id], X(v))));
    world.insert_batch(fixture.columns[1].iter().map(|&(id, v)| (ids[id], Y(v))));
    world.insert_batch(fixture.columns[2].iter().map(|&(id, v)| (ids[id], Z(v))));
    let mut query = world.query::<(&OriginalId, &X, &Y, &Z)>();
    let mut sums = Parallel::<i64>::default();
    let build_ns = start.elapsed().as_nanos();
    let hits = query.iter(&world).count();
    measure("Bevy", build_ns, hits, iterations, || {
        query.par_iter(black_box(&world)).for_each_init(
            || sums.borrow_local_mut(),
            |sum, (id, x, y, z)| **sum = (**sum).wrapping_add(value(id.0, x, y, z)),
        );
        sums.iter_mut().map(std::mem::take).fold(0, i64::wrapping_add)
    });
}

impl specs::Component for X {
    type Storage = specs::DenseVecStorage<Self>;
}
impl specs::Component for Y {
    type Storage = specs::DenseVecStorage<Self>;
}
impl specs::Component for Z {
    type Storage = specs::DenseVecStorage<Self>;
}

fn run_specs(fixture: &Fixture, iterations: usize) {
    use rayon::prelude::*;
    use specs::{Builder, Join, ParJoin, World, WorldExt};

    let start = Instant::now();
    let mut world = World::new();
    world.register::<X>();
    world.register::<Y>();
    world.register::<Z>();
    let mut ids = Vec::with_capacity(fixture.universe);
    for id in 0..fixture.universe {
        let entity = world.create_entity().build();
        assert_eq!(entity.id() as usize, id);
        ids.push(entity);
    }
    {
        let mut a = world.write_storage::<X>();
        let mut b = world.write_storage::<Y>();
        let mut c = world.write_storage::<Z>();
        for &(id, v) in &fixture.columns[0] {
            a.insert(ids[id], X(v)).unwrap();
        }
        for &(id, v) in &fixture.columns[1] {
            b.insert(ids[id], Y(v)).unwrap();
        }
        for &(id, v) in &fixture.columns[2] {
            c.insert(ids[id], Z(v)).unwrap();
        }
    }
    let entities = world.entities();
    let a = world.read_storage::<X>();
    let b = world.read_storage::<Y>();
    let c = world.read_storage::<Z>();
    let build_ns = start.elapsed().as_nanos();
    let hits = (&entities, &a, &b, &c).join().count();
    measure("Specs", build_ns, hits, iterations, || {
        black_box((&entities, &a, &b, &c))
            .par_join()
            .map(|(entity, x, y, z)| value(entity.id(), x, y, z))
            .reduce(|| 0, i64::wrapping_add)
    });
}

fn main() -> Result<(), Box<dyn Error>> {
    let args: Vec<_> = env::args_os().collect();
    let usage = "usage: rust-bench <fixture.bin> <iterations> <bevy|specs>";
    if args.len() != 4 {
        return Err(usage.into());
    }
    let iterations = args[2].to_str().ok_or(usage)?.parse::<usize>()?;
    if !(1..=4096).contains(&iterations) {
        return Err("iterations must be in 1..=4096".into());
    }
    let fixture = parse(&fs::read(&args[1])?)?;
    match args[3].to_str() {
        Some("bevy") => run_bevy(&fixture, iterations),
        Some("specs") => run_specs(&fixture, iterations),
        _ => return Err(usage.into()),
    }
    Ok(())
}
