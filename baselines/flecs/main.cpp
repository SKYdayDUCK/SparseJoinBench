#include <flecs.h>
#include "../native.hpp"

int main(int argc, char **argv) try {
    const auto [universe, columns, iterations] = load(argc, argv);
    const auto start = Clock::now();
    ecs_world_t *world = ecs_mini();
    if (!world) throw std::runtime_error("cannot initialize Flecs");
    ECS_COMPONENT(world, Velocity);
    ECS_COMPONENT(world, Position);
    ECS_COMPONENT(world, Health);

    // 避开世界与组件注册已占用的编号，原始 ID 与实体之间只差一个固定偏移。
    const ecs_entity_t base = ecs_get_max_id(world) + 1;
    for (std::int32_t id = 0; id < universe; ++id)
        ecs_make_alive(world, base + id);
    for (const auto &[id, value] : columns[0]) {
        const Velocity v{value};
        ecs_set_ptr(world, base + id, Velocity, &v);
    }
    for (const auto &[id, value] : columns[1]) {
        const Position p{value};
        ecs_set_ptr(world, base + id, Position, &p);
    }
    for (const auto &[id, value] : columns[2]) {
        const Health h{value};
        ecs_set_ptr(world, base + id, Health, &h);
    }

    ecs_query_desc_t desc{};
    desc.cache_kind = EcsQueryCacheAll;
    desc.terms[0].id = ecs_id(Velocity);
    desc.terms[1].id = ecs_id(Position);
    desc.terms[2].id = ecs_id(Health);
    for (int i = 0; i < 3; ++i) desc.terms[i].inout = EcsIn;
    ecs_query_t *query = ecs_query_init(world, &desc);
    if (!query) {
        ecs_fini(world);
        throw std::runtime_error("cannot create Flecs query");
    }
    const auto build = std::chrono::duration_cast<Nanoseconds>(Clock::now() - start);

    measure("Flecs", build, ecs_query_count(query).entities, iterations, [&]() {
        std::uint64_t sum = 0;
        auto it = ecs_query_iter(world, query);
        while (ecs_query_next(&it)) {
            const auto *x = ecs_field(&it, Velocity, 0);
            const auto *y = ecs_field(&it, Position, 1);
            const auto *z = ecs_field(&it, Health, 2);
            for (int i = 0; i < it.count; ++i) {
                sum += static_cast<std::int64_t>(x[i].value) * y[i].value + z[i].value
                     + static_cast<std::int64_t>(it.entities[i] - base) + 1;
            }
        }
        return sum;
    });
    ecs_query_fini(query);
    return ecs_fini(world);
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
