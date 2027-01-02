%
(Crash: a rapid move at the wrong height goes through the stock)
(STOCK X100 Y70 Z20)
(TOOL T1 FLAT D12)
G21 G90
T1 M6
S8000 M3
G0 X-60 Y-20
G0 Z-5
G1 X60 F1500
(Z10 is missing here)
G0 X-60 Y20
G1 X60 F1500
G0 Z10
G28
M30
%
