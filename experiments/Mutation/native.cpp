#ifdef USE_ENTT
#include <entt/entt.hpp>
#else
#include <flecs.h>
#endif
#include "../../baselines/native.hpp"

int main() try {
    constexpr int n = 1 << 20;
#ifdef USE_ENTT
    constexpr auto engine = "EnTT";
    enum class Entity : std::uint64_t {};
    entt::basic_registry<Entity> registry;
    for (int id = 0; id < n; ++id) {
        const auto entity = registry.create();
        if (entity != static_cast<Entity>(id))
            throw std::runtime_error("EnTT 实体编号与输入 ID 不一致");
        registry.emplace<Velocity>(entity, Velocity{id % 251 + 1});
        registry.emplace<Position>(entity, Position{id % 241 + 1});
        registry.emplace<Health>(entity, Health{id % 239 + 1});
    }
    auto group = registry.group<Velocity, Position, Health>();
    const auto write = [&](int id, int action) {
        // owning group 在移除和补回组件时会重新排列存储，按实体 ID 定位。
        const auto entity = static_cast<Entity>(id);
        if (action < 2)
            registry.patch<Velocity>(entity, [](Velocity &x) { ++x.value; });
        else if (action == 2)
            registry.remove<Health>(entity);
        else
            registry.emplace<Health>(entity, Health{id % 239 + 1});
    };
    const auto read = [&]() {
        std::int64_t sum = 0;
        group.each([&](Entity entity, const Velocity &x, const Position &y, const Health &z) {
            sum += static_cast<std::int64_t>(x.value) * y.value + z.value
                 + static_cast<std::int64_t>(entity) + 1;
        });
        return sum;
    };
    const auto count = [&]() { return group.size(); };
#else
    constexpr auto engine = "Flecs";
    ecs_world_t *world = ecs_mini();
    if (!world) throw std::runtime_error("无法初始化 Flecs");
    ECS_COMPONENT(world, Velocity);
    ECS_COMPONENT(world, Position);
    ECS_COMPONENT(world, Health);
    const ecs_entity_t base = ecs_get_max_id(world) + 1;
    for (int id = 0; id < n; ++id) {
        const auto entity = base + id;
        ecs_make_alive(world, entity);
        const Velocity x{id % 251 + 1};
        const Position y{id % 241 + 1};
        const Health z{id % 239 + 1};
        ecs_set_ptr(world, entity, Velocity, &x);
        ecs_set_ptr(world, entity, Position, &y);
        ecs_set_ptr(world, entity, Health, &z);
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
        throw std::runtime_error("无法创建 Flecs 查询");
    }
    const auto write = [&](int id, int action) {
        const auto entity = base + id;
        if (action < 2) {
            ++ecs_get_mut(world, entity, Velocity)->value;
            ecs_modified(world, entity, Velocity);
        } else if (action == 2) {
            ecs_remove(world, entity, Health);
        } else {
            const Health z{id % 239 + 1};
            ecs_set_ptr(world, entity, Health, &z);
        }
    };
    const auto read = [&]() {
        std::int64_t sum = 0;
        auto it = ecs_query_iter(world, query);
        while (ecs_query_next(&it)) {
            const auto *x = ecs_field(&it, Velocity, 0);
            const auto *y = ecs_field(&it, Position, 1);
            const auto *z = ecs_field(&it, Health, 2);
            for (int i = 0; i < it.count; ++i)
                sum += static_cast<std::int64_t>(x[i].value) * y[i].value + z[i].value
                     + static_cast<std::int64_t>(it.entities[i] - base) + 1;
        }
        return sum;
    };
    const auto count = [&]() { return ecs_query_count(query).entities; };
#endif

    for (int step = 0; step < 16; ++step) {
        const int action = step % 4;
        const int stride = action == 0 ? 1 : 32768;
        const auto before = Clock::now();
        for (int i = 0; i < 32; ++i) write(512 + stride * i, action);
        const auto write_ns = std::chrono::duration_cast<Nanoseconds>(Clock::now() - before).count();

        struct Batch { int k; std::int64_t read_ns, checksum; };
        Batch batches[] = {{1, 0, 0}, {8, 0, 0}, {64, 0, 0}};
        for (auto &batch : batches) {
            std::int64_t sum = 0;
            const auto start = Clock::now();
            for (int i = 0; i < batch.k; ++i) {
                // 与原横评一致，禁止优化器跨次复用归并结果。
                asm volatile("" ::: "memory");
                sum += read();
                asm volatile("" : : "r"(sum) : "memory");
            }
            batch.read_ns = std::chrono::duration_cast<Nanoseconds>(Clock::now() - start).count();
            batch.checksum = sum;
        }
        // 等三批完成后再独立取命中数，避免提前访问查询缓存。
        const auto hits = count();
        for (const auto &batch : batches)
            std::cout << engine << ',' << step << ',' << batch.k << ',' << write_ns
                      << ",0," << batch.read_ns << ',' << hits << ',' << batch.checksum << '\n';
    }
#ifndef USE_ENTT
    ecs_query_fini(query);
    return ecs_fini(world);
#else
    return 0;
#endif
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
