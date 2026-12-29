use rayon::prelude::*;
use specs::{Builder, Component, DenseVecStorage, Join, ParJoin, World, WorldExt};
use std::{hint::black_box, time::Instant};

struct X(i32);
struct Y(i32);
struct Z(i32);

impl Component for X {
    type Storage = DenseVecStorage<Self>;
}
impl Component for Y {
    type Storage = DenseVecStorage<Self>;
}
impl Component for Z {
    type Storage = DenseVecStorage<Self>;
}

fn main() {
    const N: usize = 1 << 20;
    rayon::ThreadPoolBuilder::new()
        .num_threads(16)
        .build_global()
        .unwrap();
    let mut world = World::new();
    world.register::<X>();
    world.register::<Y>();
    world.register::<Z>();
    let mut ids = Vec::with_capacity(N);
    for id in 0..N {
        let entity = world
            .create_entity()
            .with(X((id % 251 + 1) as i32))
            .with(Y((id % 241 + 1) as i32))
            .with(Z((id % 239 + 1) as i32))
            .build();
        assert_eq!(entity.id() as usize, id);
        ids.push(entity);
    }

    let entities = world.entities();
    let mut a = world.write_storage::<X>();
    let b = world.read_storage::<Y>();
    let mut c = world.write_storage::<Z>();
    for step in 0..16 {
        let phase = step % 4;
        let stride = if phase == 0 { 1 } else { 32768 };
        let start = Instant::now();
        for i in 0..32 {
            let id = 512 + stride * i;
            match phase {
                0 | 1 => a.get_mut(ids[id]).unwrap().0 += 1,
                2 => {
                    c.remove(ids[id]).unwrap();
                }
                _ => {
                    c.insert(ids[id], Z((id % 239 + 1) as i32)).unwrap();
                }
            }
        }
        let write_ns = start.elapsed().as_nanos();

        let batches = [1, 8, 64].map(|k| {
            let start = Instant::now();
            let mut checksum = 0i64;
            for _ in 0..k {
                let total = black_box((&entities, &a, &b, &c))
                    .par_join()
                    .map(|(entity, x, y, z)| {
                        i64::from(x.0) * i64::from(y.0) + i64::from(z.0) + i64::from(entity.id()) + 1
                    })
                    .reduce(|| 0, i64::wrapping_add);
                checksum = checksum.wrapping_add(black_box(total));
            }
            let checksum = black_box(checksum);
            (k, start.elapsed().as_nanos(), checksum)
        });

        // 计数留在三批读取之后，避免首批前预读。
        let hits = (&entities, &a, &b, &c).join().count();
        for (k, read_ns, checksum) in batches {
            println!("Specs,{step},{k},{write_ns},0,{read_ns},{hits},{checksum}");
        }
    }
}
