### defaults-check-inbound

Producers only at 400 regions of 1,000 entities (20 MB/s) and 800 of 500 (20 MB/s), which the relay carried at 50% CPU: they should stay under the measured inbound budget (24 MiB/s) and keep level 0.

| Point | Reps | prod_active_mean | prod_in_bps | prod_fps_per_region | relay_cpu_cores_mean | relay_cpu_cores_p95 | relay_cpu_us_per_kB_in | relay_rss_mb_max | step_down | step0_frac | load_cpu_cores_mean | loadgen_saturated |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| regions=400,entities=1000 | 2 | 400 (400-400) | 20270080 (20266805-20273355) | 4.8 (4.8-4.8) | 2.01 (2-2.01) | 2.14 (2.14-2.14) | 101.4 (101.1-101.7) | 724.7 (676-773.5) | 0 (0-0) | 1 (1-1) | 3.56 (3.53-3.59) | 0 (0-0) |
| regions=800,entities=500 | 2 | 800 (800-800) | 20088617 (20088303-20088931) | 4.76 (4.76-4.76) | 1.92 (1.9-1.94) | 2.07 (2.06-2.08) | 97.8 (97-98.7) | 702.5 (701.2-703.8) | 80 (80-80) | 0.9 (0.9-0.9) | 3.89 (3.89-3.9) | 0 (0-0) |

### defaults-check-subscribers

The 2,000 and 4,000-connection points of knee-subscribers (88 MB/s outbound at 2,000) with the defaults measured here (CPU 60%, inbound 24 MiB/s, outbound 100 MiB/s kept): the CPU gauge should leave the 2,000 point alone and act at 4,000.

| Point | Reps | sub_connected_mean | sub_out_bps | relay_cpu_cores_mean | relay_cpu_cores_p95 | lat_p50_lvl0 | lat_p99_lvl0 | step_down | step0_frac | lvlupd0_ps | lvlupd1_ps | lvlupd2_ps | lvlupd3_ps | lvlupd4_ps | lvlupd5_ps | grp_z1_coarsened_clients | violations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.count=1000,1.count=600,2.count=400 | 2 | 2000 (2000-2000) | 88208339 (88123838-88292840) | 2.18 (2.17-2.2) | 2.24 (2.24-2.24) | 39.5 (39-40) | 109 (100-118) | 0 (0-0) | 1 (1-1) | 77832 (77750-77914) | 0 (0-0) | 0 (0-0) | 9604 (9602-9605) | 0 (0-0) | 12796 (12791-12801) | 0 (0-0) | 0 (0-0) |
| 0.count=2000,1.count=1200,2.count=800 | 2 | 4000 (4000-4000) | 36391334 (34464260-38318408) | 1.62 (1.55-1.7) | 2.67 (2.66-2.69) | n/a | n/a | 64 (64-64) | 0.28 (0.24-0.32) | 0 (0-0) | 18.5 (0-37) | 525.1 (453.6-596.5) | 10782 (8708-12856) | 25708 (24643-26773) | 25075 (24965-25185) | 2000 (2000-2000) | 0 (0-0) |

### fanout-zoom

(b)(c) Cost per subscriber at each zoom (so level): 200 subscribers, 64 regions of 100 entities, budgets off and the per-subscriber output budget raised so nothing is coarsened for pressure. Zoom 1 and 2 view 16 regions at level 0, zoom 3 view 16 regions at level 3, zoom 4 and above view all 64 (zoom 4 level 3, zoom 5 and 8 level 5, aggregates).

| Point | Reps | sub_connected_mean | sub_bps_per_sub | sub_msgs_ps_per_sub | relay_cpu_cores_mean | relay_cpu_us_per_msg_out | relay_cpu_us_per_kB_out | lat_p50 | lat_p99 | lat_n | ready_p50 | ready_max | violations | stream_restarts |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.zoom=1,0.tilesX=4,0.tilesY=4 | 3 | 200 (200-200) | 78007 (77938-78075) | 72.1 (71.3-72.9) | 0.37 (0.37-0.39) | 26.3 (25.8-26.5) | 24.6 (24.5-25.3) | 1 (1-1) | 5 (5-5) | 326617 (326208-326793) | 1 (1-1) | 48 (48-68) | 0 (0-0) | 0 (0-0) |
| 0.zoom=2,0.tilesX=2,0.tilesY=2 | 3 | 200 (200-200) | 78036 (77662-78400) | 70 (67-71.3) | 0.36 (0.36-0.38) | 26.4 (26-26.6) | 24 (23.4-24.6) | 1 (0-1) | 5 (5-5) | 326500 (324978-328337) | 1 (1-1) | 50 (47-53) | 0 (0-0) | 0 (0-0) |
| 0.zoom=3,0.tilesX=1,0.tilesY=1 | 3 | 200 (200-200) | 10420 (10418-10425) | 14.2 (13.6-14.7) | 0.1 (0.09-0.1) | 34.6 (34.2-35.2) | 48.9 (45.6-49.9) | 128 (128-128) | 128 (128-128) | 67200 (67200-67200) | 1 (1-1) | 47 (46-49) | 0 (0-0) | 0 (0-0) |
| 0.zoom=4,0.tilesX=1,0.tilesY=1 | 3 | 200 (200-200) | 9589 (9584-9595) | 25.9 (25.6-27.4) | 0.16 (0.16-0.17) | 30.7 (30.6-30.7) | 85 (84.1-89.5) | -1 (-1--1) | -1 (-1--1) | 0 (0-0) | 2 (2-2) | 45 (45-46) | 0 (0-0) | 0 (0-0) |
| 0.zoom=5,0.tilesX=1,0.tilesY=1 | 3 | 200 (200-200) | 9967 (9082-9982) | 26.6 (25.1-26.7) | 0.12 (0.12-0.12) | 23.5 (22.9-23.8) | 62.8 (61.4-70.4) | -1 (-1--1) | -1 (-1--1) | 0 (0-0) | 2 (2-2) | 42 (41-43) | 0 (0-0) | 0 (0-0) |
| 0.zoom=8,0.tilesX=1,0.tilesY=1 | 3 | 200 (200-200) | 9984 (9983-9988) | 27 (24.9-27.6) | 0.12 (0.12-0.13) | 23 (22.8-23.4) | 63.1 (59.6-65) | -1 (-1--1) | -1 (-1--1) | 0 (0-0) | 2 (2-2) | 42 (42-43) | 0 (0-0) | 0 (0-0) |

### gc-mode

Workstation (framework default) against server GC at a heavy producer load (400 regions of 500 entities), relay pinned to 4 CPUs.

| Point | Reps | relay_cpu_cores_mean | relay_cpu_cores_p95 | relay_rss_mb_max | relay_threads_max | prod_in_bps | step_down |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| gc=default | 2 | 1.19 (1.19-1.19) | 1.23 (1.22-1.23) | 288.9 (285.5-292.3) | 22.5 (22-23) | 10283302 (10282986-10283618) | 0 (0-0) |
| gc=server | 2 | 0.81 (0.79-0.83) | 0.88 (0.87-0.9) | 329.2 (328.3-330) | 29 (29-29) | 10281283 (10280430-10282135) | 0 (0-0) |

### inbound-by-entities

(a) Inbound bytes per entity per frame and per region, level 0, no subscribers (regions stay at level 0 through Quality.UnwatchedLevel = 0), policy budgets off.

| Point | Reps | prod_in_bps_per_region | prod_fps_per_region | prod_bytes_per_entity_frame | prod_bytes_per_message | relay_cpu_cores_mean | relay_rss_mb_max | lat_n |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| entities=100 | 3 | 5192 (5140-5248) | 4.89 (4.83-4.94) | 10.6 (10.6-10.6) | 1063 (1062-1063) | 0.01 (0.01-0.01) | 113.7 (113.5-113.7) | 0 (0-0) |
| entities=1000 | 3 | 51585 (51174-51720) | 4.9 (4.86-4.91) | 10.5 (10.5-10.5) | 10525 (10524-10529) | 0.03 (0.03-0.03) | 123.5 (123.4-123.5) | 0 (0-0) |
| entities=25 | 3 | 1349 (1347-1364) | 4.83 (4.83-4.87) | 11.2 (11.2-11.2) | 279.3 (279.2-280.2) | 0.01 (0.01-0.01) | 108.7 (108.5-108.8) | 0 (0-0) |
| entities=500 | 3 | 25773 (25673-25960) | 4.89 (4.87-4.93) | 10.5 (10.5-10.5) | 5269 (5266-5270) | 0.02 (0.02-0.02) | 121.7 (121.6-121.9) | 0 (0-0) |

### inbound-by-level

(a) Inbound bytes per region at each ladder level, live: Quality.UnwatchedLevel sets the level of 8 unwatched regions of 250 entities (4 = kinds 7, 5 = aggregates, 6 = paused).

| Point | Reps | prod_in_bps_per_region | prod_fps_per_region | prod_bytes_per_message | relay_cpu_cores_mean | step0_mean | step1_mean | step2_mean | step3_mean | step4_mean | step7_mean | step8_mean |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Quality.UnwatchedLevel=0 | 2 | 12862 (12830-12894) | 4.87 (4.86-4.88) | 2641 (2640-2642) | 0.01 (0.01-0.01) | 8 (8-8) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| Quality.UnwatchedLevel=1 | 2 | 13062 (13010-13115) | 4.98 (4.96-5) | 13114 (13113-13115) | 0.01 (0.01-0.01) | 0 (0-0) | 8 (8-8) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| Quality.UnwatchedLevel=2 | 2 | 6657 (6629-6685) | 5 (4.99-5) | 6658 (6625-6691) | 0.01 (0.01-0.01) | 0 (0-0) | 0 (0-0) | 8 (8-8) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| Quality.UnwatchedLevel=3 | 2 | 1586 (1585-1587) | 1 (1-1) | 1587 (1585-1588) | 0 (0-0.01) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 8 (8-8) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| Quality.UnwatchedLevel=4 | 2 | 1586 (1585-1588) | 1 (1-1) | 1586 (1585-1587) | 0.01 (0.01-0.01) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 8 (8-8) | 0 (0-0) | 0 (0-0) |
| Quality.UnwatchedLevel=5 | 2 | 146.1 (146-146.2) | 0.5 (0.5-0.5) | 291.7 (291.7-291.7) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 8 (8-8) | 0 (0-0) |
| Quality.UnwatchedLevel=6 | 2 | 4.74 (4.72-4.75) | 0 (0-0) | 19 (19-19) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 8 (8-8) |

### knee-inbound

(b)(c) Producer leg only: regions x entities (zip), default policy budgets (CPU 80% of the 4 pinned cores, inbound 50 MiB/s), Quality.UnwatchedLevel = 0 so every region stays at level 0 unless the policy steps it. step_down > 0 means a gauge tripped. Run with the pre-stage-E budgets (CPU 80%, inbound 50 MiB/s, outbound 100 MiB/s) written out, so the result does not move with the defaults.

| Point | Reps | prod_active_mean | prod_in_bps | prod_fps_per_region | relay_cpu_cores_mean | relay_cpu_cores_p95 | relay_cpu_us_per_kB_in | relay_rss_mb_max | step_down | step0_frac | load_cpu_cores_mean | loadgen_saturated |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| regions=100,entities=100 | 2 | 100 (100-100) | 519807 (519453-520161) | 4.88 (4.88-4.88) | 0.06 (0.06-0.07) | 0.07 (0.07-0.07) | 127.5 (124.5-130.4) | 127.3 (127.1-127.5) | 0 (0-0) | 1 (1-1) | 0.2 (0.2-0.2) | 0 (0-0) |
| regions=100,entities=500 | 2 | 100 (100-100) | 2577530 (2568863-2586197) | 4.88 (4.87-4.9) | 0.24 (0.24-0.25) | 0.26 (0.25-0.26) | 96.7 (94.7-98.7) | 151.7 (151.4-151.9) | 0 (0-0) | 1 (1-1) | 0.41 (0.39-0.43) | 0 (0-0) |
| regions=200,entities=500 | 2 | 200 (200-200) | 5150836 (5146994-5154679) | 4.88 (4.88-4.88) | 0.62 (0.61-0.62) | 0.64 (0.64-0.65) | 122.6 (122.3-122.9) | 192.4 (191.9-192.9) | 0 (0-0) | 1 (1-1) | 0.81 (0.81-0.81) | 0 (0-0) |
| regions=400,entities=1000 | 2 | 400 (400-400) | 20328898 (20327144-20330653) | 4.82 (4.81-4.82) | 2 (1.98-2.01) | 2.08 (2.05-2.11) | 100.6 (99.9-101.2) | 587.5 (582.3-592.8) | 0 (0-0) | 1 (1-1) | 3.54 (3.51-3.56) | 0 (0-0) |
| regions=400,entities=500 | 2 | 400 (400-400) | 10292451 (10291529-10293373) | 4.87 (4.87-4.88) | 1.19 (1.19-1.19) | 1.26 (1.24-1.28) | 118.6 (118.5-118.8) | 293.2 (292.7-293.6) | 0 (0-0) | 1 (1-1) | 1.7 (1.68-1.71) | 0 (0-0) |
| regions=800,entities=1000 | 2 | 538.7 (497.8-579.6) | 26977463 (24949946-29004980) | 4.75 (4.74-4.75) | 2.19 (2.14-2.24) | 2.3 (2.26-2.34) | 83.4 (79-87.7) | 661 (658.4-663.7) | 0 (0-0) | 1 (1-1) | 5.06 (4.67-5.45) | 0 (0-0) |
| regions=800,entities=500 | 2 | 800 (800-800) | 19980389 (19945784-20014995) | 4.73 (4.72-4.74) | 1.96 (1.96-1.96) | 2.11 (2.09-2.14) | 100.2 (100.1-100.4) | 728.9 (666.3-791.6) | 0 (0-0) | 1 (1-1) | 4.1 (4.07-4.12) | 0 (0-0) |

### knee-subscribers

(b)(c) Subscribers x regions: 64 regions of 100 entities, default policy and default subscriber budget, a mix of 50% zoom 1 (16 regions), 30% zoom 3 (16 regions, level 3), 20% zoom 5 (aggregates), growing from 100 to 4,000 connections. Run with the pre-stage-E budgets (CPU 80%, inbound 50 MiB/s, outbound 100 MiB/s) written out, so the result does not move with the defaults.

| Point | Reps | sub_connected_mean | sub_out_bps | sub_msgs_ps | relay_cpu_cores_mean | relay_cpu_cores_p95 | relay_rss_mb_max | lat_p50 | lat_p99 | lat_p999 | step_down | grp_z1_coarsened_clients | connect_failures | violations | loadgen_saturated |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.count=1000,1.count=600,2.count=400 | 2 | 2000 (2000-2000) | 88342919 (88262118-88423720) | 44682 (43804-45559) | 2.18 (2.16-2.2) | 2.23 (2.21-2.25) | 294.9 (293.9-295.8) | 50.5 (48-53) | 384 (384-384) | 384 (384-384) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| 0.count=150,1.count=90,2.count=60 | 2 | 300 (300-300) | 13282783 (13241017-13324549) | 13556 (13266-13845) | 0.46 (0.46-0.47) | 0.48 (0.48-0.49) | 170 (169.7-170.2) | 1 (1-1) | 128 (128-128) | 128 (128-128) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| 0.count=2000,1.count=1200,2.count=800 | 2 | 4000 (4000-4000) | 74731306 (74395359-75067254) | 5962 (5947-5976) | 2.86 (2.86-2.86) | 2.98 (2.95-3.01) | 444.4 (442.5-446.3) | 564.5 (552-577) | 1400 (1400-1400) | 1400 (1400-1400) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| 0.count=50,1.count=30,2.count=20 | 2 | 100 (100-100) | 4415565 (4411930-4419201) | 4669 (4659-4678) | 0.24 (0.24-0.24) | 0.25 (0.25-0.25) | 151.7 (151.5-151.9) | 0 (0-0) | 128 (128-128) | 128 (128-128) | 0 (0-0) | 1.5 (1-2) | 0 (0-0) | 0 (0-0) | 0 (0-0) |
| 0.count=500,1.count=300,2.count=200 | 2 | 1000 (1000-1000) | 44306587 (44253240-44359935) | 42768 (42484-43051) | 1.38 (1.36-1.39) | 1.43 (1.41-1.46) | 224.3 (221.6-227.1) | 2.5 (2-3) | 128 (128-128) | 384 (384-384) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 0 (0-0) |

### ladder-cpu-gauge

(e) CPU gauge without inbound evidence: CPU budget 8% of the 4 pinned cores (0.32 core; 400 viewers cost about 0.47 core), 400 zoom-1 viewers of 16 of 64 regions; inbound and outbound budgets off. The heaviest addresses should be coarsened (producers are never stepped), then recover after 380 of them leave at 100 s.

| Point | Reps | sub_connected_mean | sub_out_bps | relay_cpu_cores_mean | step_down | lvlupd0_ps | lvlupd1_ps | lvlupd2_ps | lvlupd3_ps | lvlupd5_ps | lvlupd6_ps |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 1 | 211.1 | 5182364 | 0.16 | 192 | 567 | 108.8 | 1320 | 763.2 | 0 | 0 |

### ladder-inbound-ramp

(e) Inbound overload: the inbound budget is cut to 3 MiB/s; 40 regions of 200 entities grow by 40 every 10 s to 400 (about 4.2 MB/s at level 0), hold, then 300 regions leave at 130 s and the rest recover (16 watchers at zoom 1). Read levels over time from the series file.

| Point | Reps | prod_active_mean | prod_in_bps | step0_frac | step_down | step_up | relay_cpu_cores_mean | relay_rss_mb_max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 1 | 164.5 | 1463734 | 0.74 | 460 | 145 | 0.24 | 202.3 |

### ladder-outbound-ramp

(e) Anonymous-subscriber overload: outbound budget 4 MiB/s; six groups of 60 zoom-1 viewers (16 regions of 100 entities each, 8 per address) join every 20 s from 10 s, 95% leave at 160 s. Levels seen by clients and bytes per client over time are in the series file.

| Point | Reps | sub_connected_mean | sub_out_bps | step_down | relay_cpu_cores_mean | lvlupd0_ps | lvlupd1_ps | lvlupd2_ps | lvlupd3_ps | lvlupd4_ps | lvlupd5_ps | lvlupd6_ps | sub_closed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 1 | 118.7 | 1816278 | 300 | 0.11 | 375.9 | 83.8 | 144.8 | 245.8 | 570.3 | 283.2 | 0 | 0 |

### pause-resume

(e) Pause and resume: 20 regions of 100 entities, unwatched regions pause (Quality.UnwatchedLevel = 6 after 1 s); 40 zoom-1 viewers arrive at 25 s (resume, time to a snapshot of every region = ready), leave at 55 s, and 40 more arrive at 80 s.

| Point | Reps | ready_n | ready_p50 | ready_p95 | ready_max | ttfs_p50 | ttfs_max | step8_mean | step0_mean | step_down | step_up | violations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 3 | 80 (80-80) | 2960 (2850-3000) | 3540 (3350-3550) | 3640 (3450-3650) | 2960 (2850-3000) | 3640 (3450-3650) | 9.5 (9.5-9.5) | 10.5 (10.5-10.5) | 40 (40-40) | 40 (40-40) | 0 (0-0) |

### reconnect-storm

(f) Reconnect storms: 1,000 subscribers (600 zoom 1, 400 zoom 3) connect within 5 s, then 20%, 50% and all reconnect within 2-3 s (at 30, 55, 85 s); at 120 s half the producers restart cleanly and at 145 s half drop their connection (snapshot healing). ev_* metrics give each event's time to a consistent state (ready: every viewport region has a snapshot; heal: a restarted region's snapshot reaches a subscriber). Run with the pre-stage-E budgets (CPU 80%, inbound 50 MiB/s, outbound 100 MiB/s) written out, so the result does not move with the defaults.

| Point | Reps | sub_connected_mean | relay_cpu_cores_max | relay_rss_mb_max | connect_failures | violations | stream_restarts | producer_reconnects | close_1008 | close_4004 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 2 | 979.5 (979.5-979.5) | 1.46 (1.42-1.5) | 217.4 (216.6-218.3) | 0 (0-0) | 0 (0-0) | 6701 (6699-6702) | 0 (0-0) | n/a | n/a |

### slow-stalled

(d) Slow and stalled subscribers: 50 normal readers, 20 slow readers (250 ms pause per message), 10 that stop reading for 45 s and 10 for 80 s, zoom 1 over 16 regions of 200 entities, default relay settings (output budget 256 KiB/s, close after 30 s, pings every 30 s with a 30 s pong timeout). Producers must not stall; slow readers get coarser; long-stalled ones are closed; the age of what a resumed client reads shows what the kernel buffers held. Run with the pre-stage-E budgets (CPU 80%, inbound 50 MiB/s, outbound 100 MiB/s) written out, so the result does not move with the defaults.

| Point | Reps | prod_fps_per_region | prod_in_bps_per_region | relay_rss_mb_start | relay_rss_mb_max | relay_cpu_cores_mean | grp_normal_bps_per_client | grp_slow_bps_per_client | grp_slow_coarsened_clients | grp_stalled45_closed_clients | grp_stalled80_closed_clients | lat_slow_p50 | lat_slow_p99 | close_1008 | close_1001 | violations | step_changes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 3 | 4.88 (4.86-4.89) | 10346 (10305-10358) | 134.8 (131.1-136.4) | 181.2 (180.2-184) | 0.17 (0.17-0.17) | 146917 (146914-147521) | 7128 (7123-7185) | 0 (0-0) | 0 (0-0) | 10 (10-10) | 35020 (35000-35060) | 40990 (40990-40990) | n/a | n/a | 0 (0-0) | 0 (0-0) |

### soak

(d) Memory boundedness: 100 regions of 100 entities (70% moving, 5 flickering, 1 replaced per second, 6 opt-outs per minute per region), 330 subscribers (zoom 1, 3, 5, ten slow readers), default relay settings, 6 minutes after warm-up. Run with the pre-stage-E budgets (CPU 80%, inbound 50 MiB/s, outbound 100 MiB/s) written out, so the result does not move with the defaults.

| Point | Reps | relay_rss_mb_start | relay_rss_mb_end | relay_rss_mb_max | relay_rss_slope_mb_min | relay_cpu_cores_mean | relay_threads_max | relay_fds_max | sub_connected_mean | lat_p50 | lat_p99 | step_changes | violations | sub_closed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 1 | 173.8 | 180.9 | 233.1 | -1.43 | 0.43 | 22 | 609 | 303.1 | 1 | 128 | 0 | 0 | 10 |

### state-rate

(g) The per-entity state rate limit: 20 regions of 200 entities, 100 entities per region change colour four times per second (a flickering-texture script), 20 zoom-1 viewers; Control.StateMinIntervalMs of 250, 500, 1000 and 4000 ms (4/s, 2/s, 1/s, one per 4 s). The per-subscriber output budget is raised so that the viewers' own pressure steps do not confound the byte counts.

| Point | Reps | prod_in_bps_per_region | prod_bytes_per_message | sub_bps_per_sub | relay_cpu_cores_mean | violations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Control.StateMinIntervalMs=1000 | 3 | 11870 (11856-11912) | 2444 (2442-2448) | 180218 (180033-180944) | 0.08 (0.08-0.09) | 0 (0-0) |
| Control.StateMinIntervalMs=250 | 3 | 14170 (14152-14200) | 2906 (2905-2907) | 217059 (216908-217577) | 0.1 (0.1-0.1) | 0 (0-0) |
| Control.StateMinIntervalMs=4000 | 3 | 10711 (10616-10724) | 2199 (2197-2208) | 161424 (160261-161830) | 0.08 (0.07-0.08) | 0 (0-0) |
| Control.StateMinIntervalMs=500 | 3 | 12964 (12881-13018) | 2646 (2645-2647) | 197817 (196386-198595) | 0.09 (0.09-0.1) | 0 (0-0) |

### state-rate-baseline

(g) The same regions without the flicker script (the cost of motion alone), state limit 1 s. The per-subscriber output budget is raised so that the viewers' own pressure steps do not confound the byte counts.

| Point | Reps | prod_in_bps_per_region | prod_bytes_per_message | sub_bps_per_sub | relay_cpu_cores_mean | violations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| - | 3 | 10310 (10292-10382) | 2117 (2115-2117) | 155320 (155008-156401) | 0.08 (0.08-0.08) | 0 (0-0) |

### trial-outbound-64

A rejected candidate: the same 2,000 and 4,000-connection points with the outbound budget cut to 64 MiB/s (CPU 60%, inbound 24 MiB/s written out). The outbound gauge coarsened every zoom-1 viewer at 2,000 connections, where the relay was healthy, and the age of frames rose to 1.7 s (level 2 batching) for no gain.

| Point | Reps | sub_connected_mean | sub_out_bps | relay_cpu_cores_mean | relay_cpu_cores_p95 | lat_p50_lvl0 | lat_p99_lvl0 | step_down | step0_frac | lvlupd0_ps | lvlupd1_ps | lvlupd2_ps | lvlupd3_ps | lvlupd4_ps | lvlupd5_ps | grp_z1_coarsened_clients | violations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.count=1000,1.count=600,2.count=400 | 2 | 2000 (2000-2000) | 43568950 (43540396-43597505) | 0.99 (0.98-1) | 1.62 (1.59-1.65) | n/a | n/a | 64 (64-64) | 0 (0-0) | 0 (0-0) | 0 (0-0) | 15207 (15152-15262) | 1881 (1874-1888) | 0 (0-0) | 13778 (13776-13779) | 1000 (1000-1000) | 0 (0-0) |
| 0.count=2000,1.count=1200,2.count=800 | 2 | 4000 (4000-4000) | 35230755 (34653827-35807683) | 1.55 (1.53-1.58) | 2.72 (2.63-2.81) | n/a | n/a | 64 (64-64) | 0.24 (0.24-0.24) | 0 (0-0) | 0 (0-0) | 201.6 (172.2-231.1) | 10846 (10460-11231) | 26723 (26477-26970) | 25733 (25643-25822) | 2000 (2000-2000) | 0 (0-0) |

