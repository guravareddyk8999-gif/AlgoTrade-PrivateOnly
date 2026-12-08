from thrift.protocol.TCompactProtocol import TCompactProtocol
from thrift.transport.TTransport import TMemoryBuffer
from thrift.Thrift import TType
import struct,glob

def val(p,t):
 if t==TType.STRUCT:
  d={};p.readStructBegin()
  while True:
   _,k,i=p.readFieldBegin()
   if k==0:break
   d[i]=val(p,k);p.readFieldEnd()
  p.readStructEnd();return d
 if t in (TType.LIST,TType.SET):
  k,n=p.readListBegin();a=[val(p,k) for _ in range(n)];p.readListEnd();return a
 if t==TType.STRING:return p.readBinary()
 return {TType.BOOL:p.readBool,TType.BYTE:p.readByte,TType.I16:p.readI16,TType.I32:p.readI32,TType.I64:p.readI64,TType.DOUBLE:p.readDouble}[t]()
def decode(b):
 t=TMemoryBuffer(b);v=val(TCompactProtocol(t),TType.STRUCT);return v,t.cstringio_buf.tell()
def footer(b):
 n=struct.unpack('<I',b[-8:-4])[0];return decode(b[-8-n:-8])[0]
if __name__=='__main__':
 b=open(glob.glob('/mnt/data/*.parquet')[0],'rb').read();f=footer(b);print(f[2]);print('rows',f[3]);print('rg',len(f[4]));
 for c in f[4][0][1]:
  m=c[3];print({k:m[k] for k in [1,2,3,4,5,6,7,9]});o=m.get(11,m[9]);print(decode(b[o:o+2000])[0])

import ctypes as C, numpy as np,pandas as pd
lib=C.CDLL('libsnappy.so.1');lib.snappy_uncompress.argtypes=[C.c_char_p,C.c_size_t,C.c_void_p,C.POINTER(C.c_size_t)];lib.snappy_uncompress.restype=C.c_int
def uncompress(b,n):
 dst=C.create_string_buffer(n);sz=C.c_size_t(n);assert lib.snappy_uncompress(b,len(b),dst,C.byref(sz))==0 and sz.value==n;return dst.raw

def varint(b,i):
 v=0;s=0
 while True:
  x=b[i];i+=1;v|=(x&127)<<s;s+=7
  if x<128:return v,i

def hybrid(b,w,n):
 i=0;out=[];count=0
 while count<n:
  h,i=varint(b,i)
  if h&1:
   k=(h>>1)*8;size=k*w//8
   if w:
    bits=np.unpackbits(np.frombuffer(b[i:i+size],dtype=np.uint8),bitorder='little').reshape(k,w);a=bits@(1<<np.arange(w,dtype=np.int64))
   else:a=np.zeros(k,dtype=np.int64)
   i+=size
  else:
   k=h>>1;size=(w+7)//8;a=np.full(k,int.from_bytes(b[i:i+size],'little'),dtype=np.int64);i+=size
  assert k>0;out.append(a);count+=k
 return np.concatenate(out)[:n]
def plain(b,t,n):
 if t in (2,5):return np.frombuffer(b,dtype='<i8' if t==2 else '<f8',count=n)
 if t==6:
  a=[];i=0
  for _ in range(n):
   k=int.from_bytes(b[i:i+4],'little');i+=4;a.append(b[i:i+k].decode());i+=k
  return np.array(a,dtype=object)
 raise ValueError(t)
def read(path):
 b=open(path,'rb').read();f=footer(b);groups=[]
 for rg in f[4]:
  cols={}
  for col in rg[1]:
   m=col[3];name=m[3][0].decode();t=m[1];o=m.get(11,m[9]);end=o+m[7];parts=[];dictionary=None
   assert m[4]==1
   while o<end:
    h,size=decode(b[o:end]);o+=size;body=uncompress(b[o:o+h[3]],h[2]);o+=h[3]
    if h[1]==2:dictionary=plain(body,t,h[7][1]);continue
    assert h[1]==0,h
    ph=h[5];n=ph[1];l=int.from_bytes(body[:4],'little');defs=hybrid(body[4:4+l],1,n);assert np.all(defs==1),name;data=body[4+l:]
    if ph[2] in (2,8):a=dictionary[hybrid(data[1:],data[0],n)]
    elif ph[2]==0:a=plain(data,t,n)
    else:raise ValueError(ph)
    parts.append(a)
   cols[name]=np.concatenate(parts);assert len(cols[name])==rg[3]
  groups.append(pd.DataFrame(cols))
 d=pd.concat(groups,ignore_index=True);d.datetime=pd.to_datetime(d.datetime,unit='us');assert len(d)==f[3];return d
