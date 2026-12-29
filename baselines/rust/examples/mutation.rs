use bevy_ecs::{component::Component, world::World};
use bevy_tasks::{ComputeTaskPool, TaskPoolBuilder};
use bevy_utils::Parallel;
use std::{hint::black_box, time::Instant};

#[derive(Component)]
struct OriginalId(u32);
#[derive(Component)]
struct X(i32);
#[derive(Component)]
struct Y(i32);
#[derive(Component)]
struct Z(i32);

fn main() {
    const N: usize = 1 << 20;
    ComputeTaskPool::get_or_init(|| TaskPoolBuilder::new().num_threads(16).build());
    let mut world = World::new();
    let ids: Vec<_> = world
        .spawn_batch((0..N).map(|id| {
            (
                OriginalId(id as u32),
                X((id % 251 + 1) as i32),
                Y((id % 241 + 1) as i32),
                Z((id % 239 + 1) as i32),
            )
        }))
        .collect();
    let mut query = world.query::<(&OriginalId, &X, &Y, &Z)>();
    let mut sums = Parallel::<i64>::default();

    for step in 0..16 {
        let phase = step % 4;
        let stride = if phase == 0 { 1 } else { 32768 };
        let start = Instant::now();
        for i in 0..32 {
            let id = 512 + stride * i;
            match phase {
                0 | 1 => world.get_mut::<X>(ids[id]).unwrap().0 += 1,
                2 => {
                    world.entity_mut(ids[id]).remove::<Z>();
                }
                _ => {
                    world.entity_mut(ids[id]).insert(Z((id % 239 + 1) as i32));
                }
            }
        }
        let write_ns = start.elapsed().as_nanos();

        let batches = [1, 8, 64].map(|k| {
            let start = Instant::now();
            let mut checksum = 0i64;
            for _ in 0..k {
                query.par_iter(black_box(&world)).for_each_init(
                    || sums.borrow_local_mut(),
                    |sum, (id, x, y, z)| {
                        let value = i64::from(x.0) * i64::from(y.0)
                            + i64::from(z.0)
                            + i64::from(id.0)
                            + 1;
                        **sum = (**sum).wrapping_add(value);
                    },
                );
                let total = sums.iter_mut().map(std::mem::take).fold(0, i64::wrapping_add);
                checksum = checksum.wrapping_add(black_box(total));
            }
            let checksum = black_box(checksum);
            (k, start.elapsed().as_nanos(), checksum)
        });

        // 计数放在三个批次之后，避免提前更新查询缓存。
        let hits = query.iter(&world).count();
        for (k, read_ns, checksum) in batches {
            println!("Bevy,{step},{k},{write_ns},0,{read_ns},{hits},{checksum}");
        }
    }
}
